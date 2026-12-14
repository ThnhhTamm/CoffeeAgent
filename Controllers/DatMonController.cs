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

        private sealed record PendingRobotOrder(
            string Token,
            int MaBan,
            int MaSanPham,
            string TenSanPham,
            int SoLuong,
            string Size,
            string GhiChu,
            DateTime ExpiresAt);

        private static readonly ConcurrentDictionary<string, PendingRobotOrder> PendingRobotOrders = new();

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
                @"^(dung|dung roi|da dung|da dung roi|ok|okay|oke|duoc|chot|chot don|gui|gui di|gui luon|len don|u|vang|da vang|chuan|chuan roi|chinh xac)$");
        }

        private static bool IsNegativeSpeech(string text)
        {
            string norm = NormalizeProductText(text);
            if (string.IsNullOrWhiteSpace(norm)) return false;

            return Regex.IsMatch(
                norm,
                @"^(khong|khong dung|khong phai|sai|sai roi|chua dung|huy|bo|doi lai|noi lai|nham roi)$");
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

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(apiKey)) return null;

            try
            {
                string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash-preview-tts:generateContent?key={Uri.EscapeDataString(apiKey)}";

                var payload = new JsonObject
                {
                    ["contents"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["parts"] = new JsonArray
                            {
                                new JsonObject { ["text"] = cleanText }
                            }
                        }
                    },
                    ["generationConfig"] = new JsonObject
                    {
                        ["responseModalities"] = new JsonArray { "AUDIO" },
                        ["speechConfig"] = new JsonObject
                        {
                            ["voiceConfig"] = new JsonObject
                            {
                                ["prebuiltVoiceConfig"] = new JsonObject
                                {
                                    ["voiceName"] = "Aoede"
                                }
                            }
                        }
                    }
                };

                using var res = await _httpClient.PostAsync(
                    url,
                    new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));

                if (!res.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Gemini TTS HTTP {Status}: {Body}", (int)res.StatusCode, await res.Content.ReadAsStringAsync());
                    return null;
                }

                var doc = JsonNode.Parse(await res.Content.ReadAsStringAsync());
                var inlineData = doc?["candidates"]?[0]?["content"]?["parts"]?[0]?["inlineData"];
                string? base64Audio = inlineData?["data"]?.GetValue<string>();
                string mimeType = inlineData?["mimeType"]?.GetValue<string>() ?? "audio/L16;rate=24000";

                if (string.IsNullOrWhiteSpace(base64Audio)) return null;

                byte[] rawBytes = Convert.FromBase64String(base64Audio);
                if (mimeType.Contains("L16", StringComparison.OrdinalIgnoreCase) || mimeType.Contains("pcm", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] wavBytes = WrapPcmToWav(rawBytes, 24000, 1, 16);
                    if (TtsWavCache.Count < 150)
                        TtsWavCache[cacheKey] = wavBytes;
                    return wavBytes;
                }

                return rawBytes;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gemini TTS failed.");
                return null;
            }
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

            return File(wavBytes, "audio/wav");
        }

        private static byte[] WrapPcmToWav(byte[] pcmData, int sampleRate, short channels, short bitsPerSample)
        {
            int byteRate = sampleRate * channels * (bitsPerSample / 8);
            short blockAlign = (short)(channels * (bitsPerSample / 8));
            using var ms = new MemoryStream(44 + pcmData.Length);
            using var writer = new BinaryWriter(ms);

            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + pcmData.Length);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write(blockAlign);
            writer.Write(bitsPerSample);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(pcmData.Length);
            writer.Write(pcmData);

            return ms.ToArray();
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
                "SUGGEST_ITEMS" => "Dạ, quán mình có mấy món này rất được ưa chuộng. Bạn xem gợi ý bên dưới hoặc nói tên món mình thích để mình lên đơn nhé!",
                _ => "Dạ, mình đã tiếp nhận yêu cầu của bạn. Bạn cần mình hỗ trợ thêm gì không ạ?"
            };
        }

        private static string BuildOrderConfirmationReply(JsonNode? node, string? tenBan = null)
        {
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
            string tableText = string.IsNullOrWhiteSpace(tenBan) ? "" : $" cho {tenBan}";

            return $"Dạ Bé Phin đã thêm {quantity} {name}{sizeText}{noteText} vào bản nháp{tableText} rồi ạ. Đúng món này để mình gửi xuống quầy luôn bạn nhé?";
        }

        private static string BuildOrderAddedReply(JsonNode? node, string? tenBan = null)
        {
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
            string tableText = string.IsNullOrWhiteSpace(tenBan) ? "" : $" cho {tenBan}";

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

                // 1. Ưu tiên tìm đúng theo tên số bàn (VD: "Bàn 01", "Tầng 1 - Bàn 01") trước để tránh lệch ID
                ban = allBans.FirstOrDefault(b =>
                    Regex.IsMatch(b.TenBan.Trim(), $@"(?:bàn|ban)\s*(?:số\s*)?0*{Regex.Escape(numStr)}$", RegexOptions.IgnoreCase) ||
                    b.TenBan.Trim() == paddedStr ||
                    b.TenBan.Trim() == numStr);

                // 2. Nếu không khớp theo tên thì mới tìm theo MaBan
                if (ban == null)
                {
                    ban = allBans.FirstOrDefault(b => b.MaBan == resolvedId.Value);
                }

                // 3. Nếu chưa có bàn này thì tạo mới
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

            var danhMucs = await _context.DanhMucs.ToListAsync();
            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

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

        // 3. API AI AGENT ROBOT BARISTA (Tin nhắn văn bản + khớp nhanh món tức thì)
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
                    audioBase64 = (string?)null,
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = await _context.Bans.FindAsync(req!.MaBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int maBan = ban?.MaBan ?? 1;
            string tenBanHienThi = ban?.TenBan ?? $"Bàn {maBan:D2}";

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

            var pendingDraft = GetActivePendingOrderForTable(maBan);
            if (pendingDraft != null)
            {
                if (IsAffirmativeSpeech(msg))
                {
                    return await ThucThiChotDonBanNhap(pendingDraft, sanPhams, msg);
                }
                if (IsNegativeSpeech(msg))
                {
                    ClearPendingOrdersForTable(maBan);
                    string cancelReply = "Dạ không sao ạ, mình đã hủy món vừa rồi. Bạn muốn đổi sang món gì thì nói hoặc nhắn lại giúp mình nhé!";
                    return Ok(new
                    {
                        transcript = msg,
                        reply = cancelReply,
                        audioBase64 = (string?)null,
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null
                    });
                }
            }

            // KHỚP NHANH MÓN TRỰC TIẾP TRONG DB (< 50ms) KHÔNG CẦN ĐỢI GEMINI NẾU KHÁCH GỌI ĐÚNG TÊN MÓN
            string normMsg = NormalizeProductText(msg);
            bool isQuestionOrSuggest = normMsg.Contains("goi y") || normMsg.Contains("tu van") ||
                                       normMsg.Contains("co gi") || normMsg.Contains("menu") ||
                                       normMsg.Contains("bao nhieu") || normMsg.Contains("gia");

            if (!isQuestionOrSuggest)
            {
                var matchedSp = sanPhams
                    .OrderByDescending(s => s.TenSanPham.Length)
                    .FirstOrDefault(s =>
                    {
                        string normSp = NormalizeProductText(s.TenSanPham);
                        return !string.IsNullOrWhiteSpace(normSp) &&
                               (" " + normMsg + " ").Contains(" " + normSp + " ", StringComparison.Ordinal);
                    });

                if (matchedSp != null)
                {
                    int soLuong = 1;
                    var qtyMatch = Regex.Match(normMsg, @"\b(\d+)\b");
                    if (qtyMatch.Success && int.TryParse(qtyMatch.Groups[1].Value, out int parsedQty) && parsedQty >= 1 && parsedQty <= 20)
                    {
                        soLuong = parsedQty;
                    }

                    string size = "M";
                    if (Regex.IsMatch(normMsg, @"\b(size l|co lon|ly lon)\b")) size = "L";
                    else if (Regex.IsMatch(normMsg, @"\b(size s|co nho|ly nho)\b")) size = "S";

                    var notes = new List<string>();
                    if (normMsg.Contains("it da")) notes.Add("Ít đá");
                    else if (normMsg.Contains("khong da")) notes.Add("Không đá");
                    else if (normMsg.Contains("nhieu da")) notes.Add("Nhiều đá");

                    if (normMsg.Contains("it duong")) notes.Add("Ít đường");
                    else if (normMsg.Contains("khong duong")) notes.Add("Không đường");
                    else if (normMsg.Contains("nhieu duong")) notes.Add("Nhiều đường");

                    var fastArgs = new JsonObject
                    {
                        ["ma_san_pham"] = matchedSp.MaSanPham,
                        ["so_luong"] = soLuong,
                        ["size"] = size,
                        ["ghi_chu"] = string.Join(", ", notes)
                    };

                    var fastExec = ToolTaoDonChoXacNhan(fastArgs, maBan, sanPhams, msg, isVoiceInput: false);
                    if (fastExec.Action == "ORDER_CONFIRMATION_REQUIRED")
                    {
                        string fastReply = BuildVoiceToolReply(fastExec.Action, fastExec.Result, tenBanHienThi);
                        var pendingNode = JsonNode.Parse(JsonSerializer.Serialize(fastExec.Result));
                        return Ok(new
                        {
                            transcript = msg,
                            reply = fastReply,
                            audioBase64 = (string?)null,
                            action = fastExec.Action,
                            shouldListenNext = true,
                            suggestedItems = Array.Empty<object>(),
                            pendingOrder = pendingNode
                        });
                    }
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

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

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
                return BadRequest(new { success = false, reply = dupReply, audioBase64 = (string?)null, action = "NONE" });
            }

            if (!sanPhams.Any(s => s.MaSanPham == removedDraft.MaSanPham))
            {
                string oosReply = "Món này hiện tạm hết hàng. Bạn chọn món khác giúp mình nhé!";
                return BadRequest(new { success = false, reply = oosReply, audioBase64 = (string?)null, action = "NONE" });
            }

            var ban = await _context.Bans.FindAsync(removedDraft.MaBan);
            string tenBan = ban?.TenBan ?? $"Bàn {removedDraft.MaBan:D2}";

            var args = new JsonObject
            {
                ["ma_san_pham"] = removedDraft.MaSanPham,
                ["so_luong"] = removedDraft.SoLuong,
                ["size"] = removedDraft.Size,
                ["ghi_chu"] = removedDraft.GhiChu
            };

            var result = await ToolThemMonVaoBan(args, removedDraft.MaBan, sanPhams);
            bool added = result.Action == "ORDER_ADDED";
            string replyText = BuildVoiceToolReply(result.Action, result.Result, tenBan);

            return StatusCode(added ? 200 : 400, new
            {
                success = added,
                transcript = transcript,
                reply = replyText,
                audioBase64 = (string?)null,
                action = result.Action,
                shouldListenNext = false,
                suggestedItems = Array.Empty<object>(),
                pendingOrder = (object?)null
            });
        }

        [HttpPost]
        public IActionResult HuyDonChoXacNhan([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req != null)
            {
                if (!string.IsNullOrWhiteSpace(req.Token))
                    PendingRobotOrders.TryRemove(req.Token, out _);
                ClearPendingOrdersForTable(req.MaBan);
            }

            string replyText = "Dạ không sao ạ, mình chưa thêm món vào đơn. Bạn nói lại món muốn gọi giúp mình nhé!";
            return Ok(new
            {
                success = true,
                reply = replyText,
                audioBase64 = (string?)null,
                action = "NONE",
                shouldListenNext = true,
                suggestedItems = Array.Empty<object>()
            });
        }

        // XỬ LÝ GIỌNG NÓI WAV DỰ PHÒNG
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
                    audioBase64 = (string?)null,
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = await _context.Bans.FindAsync(maBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int resolvedMaBan = ban?.MaBan ?? 1;
            string tenBan = ban?.TenBan ?? $"Bàn {resolvedMaBan:D2}";

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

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
                bool hasPending = existingDraft != null;

                string menuCompact = string.Join("\n", sanPhams.Select(s =>
                    $"{s.MaSanPham}|{s.TenSanPham}|{(LaMonAn(s) ? "Food" : "Drink")}|{s.DonGia:0}"));

                string singleStepPrompt = $@"Bạn là Bé Phin AI – trợ lý đặt món thông minh và dễ thương tại {tenBan}.
Nghe file âm thanh của khách và trả về DUY NHẤT 1 JSON hợp lệ (không markdown):
{{
  ""transcript"": ""câu khách vừa nói bằng tiếng Việt"",
  ""intent"": ""ORDER | CONFIRM_YES | CONFIRM_NO | SUGGEST | STAFF | PAYMENT | CHAT"",
  ""ma_san_pham"": 0,
  ""so_luong"": 1,
  ""size"": ""M"",
  ""ghi_chu"": """",
  ""tu_khoa"": """",
  ""noi_dung"": """",
  ""reply"": ""câu trả lời ngắn gọn, ấm áp dưới 22 từ""
}}
Quy tắc:
1. Trạng thái bàn hiện tại: {(hasPending ? $"ĐANG CHỜ KHÁCH XÁC NHẬN MÓN '{existingDraft!.TenSanPham}'" : "CHƯA CÓ ĐƠN NHÁP")}.
2. Nếu đang chờ xác nhận và khách nói đồng ý (đúng, vâng, ok, chốt, gửi đi, chuẩn...): intent=""CONFIRM_YES"".
3. Nếu đang chờ xác nhận và khách từ chối/đổi ý (không, sai rồi, đổi lại...): intent=""CONFIRM_NO"".
4. Nếu khách gọi món có trong thực đơn (kể cả nói ngắn gọn như 'cà phê', 'trà đào', 'bạc xỉu'): intent=""ORDER"", điền đúng ma_san_pham tương ứng nhất trong thực đơn, so_luong, size (S/M/L, để trống nếu là Food), ghi_chu (VD: Ít đá, ít đường). Không bịa món ngoài thực đơn.
5. Nếu khách xin gợi ý món: intent=""SUGGEST"", tu_khoa phù hợp.
6. Nếu khách gọi nhân viên/xin nước/khăn: intent=""STAFF"", noi_dung yêu cầu.
7. Nếu khách đòi tính tiền/thanh toán: intent=""PAYMENT"".
8. Nếu âm thanh không có tiếng người nói rõ: transcript="""", intent=""CHAT"".
Thực đơn (MaSanPham|Ten|Loai|Gia):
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
                        ["temperature"] = 0.1,
                        ["responseMimeType"] = "application/json"
                    }
                };

                using var res = await _httpClient.PostAsync(
                    endpoint,
                    new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));

                string rawBody = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Gemini single-step voice HTTP {Status}: {Body}", (int)res.StatusCode, rawBody);
                    string errReply = "Dạ đường truyền tới trợ lý đang hơi chậm. Bạn thử nói lại giúp mình nhé!";
                    return Ok(new
                    {
                        transcript = "",
                        reply = errReply,
                        audioBase64 = (string?)null,
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                var doc = JsonNode.Parse(rawBody);
                string jsonText = doc?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "{}";
                var ai = JsonNode.Parse(jsonText);

                string transcript = (ai?["transcript"]?.GetValue<string>() ?? "").Trim();
                string intent = (ai?["intent"]?.GetValue<string>() ?? "CHAT").Trim().ToUpperInvariant();
                string reply = (ai?["reply"]?.GetValue<string>() ?? "").Trim();

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    string unclearReply = existingDraft != null
                        ? $"Mình chưa nghe rõ câu trả lời. Nếu đúng món {existingDraft.TenSanPham} thì bạn nói Đúng giúp mình nhé!"
                        : "Dạ mình chưa nghe rõ lời bạn. Bạn nói gần micro hơn và thử lại nhé!";
                    return Ok(new
                    {
                        transcript = "",
                        reply = unclearReply,
                        audioBase64 = (string?)null,
                        action = "NONE",
                        shouldListenNext = existingDraft != null,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (existingDraft != null && (intent == "CONFIRM_YES" || IsAffirmativeSpeech(transcript)))
                {
                    return await ThucThiChotDonBanNhap(existingDraft, sanPhams, transcript);
                }

                if (existingDraft != null && (intent == "CONFIRM_NO" || IsNegativeSpeech(transcript)))
                {
                    ClearPendingOrdersForTable(resolvedMaBan);
                    string cancelReply = "Dạ không sao ạ, mình đã hủy món vừa rồi. Bạn muốn gọi món gì thì nói lại giúp mình nhé!";
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = cancelReply,
                        audioBase64 = (string?)null,
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null
                    });
                }

                if (existingDraft == null && (intent == "CONFIRM_YES" || IsAffirmativeSpeech(transcript)))
                {
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = "Dạ hiện chưa có món nào đang chờ xác nhận. Bạn nói tên món muốn gọi giúp mình nhé!",
                        audioBase64 = (string?)null,
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (intent == "ORDER")
                {
                    var args = new JsonObject
                    {
                        ["ma_san_pham"] = ai?["ma_san_pham"]?.GetValue<int>() ?? 0,
                        ["so_luong"] = ai?["so_luong"]?.GetValue<int>() ?? 1,
                        ["size"] = ai?["size"]?.GetValue<string>() ?? "M",
                        ["ghi_chu"] = ai?["ghi_chu"]?.GetValue<string>() ?? ""
                    };

                    var exec = ToolTaoDonChoXacNhan(args, resolvedMaBan, sanPhams, transcript, isVoiceInput: true);
                    string replyText = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    JsonNode? pendingNode = exec.Action == "ORDER_CONFIRMATION_REQUIRED"
                        ? JsonNode.Parse(JsonSerializer.Serialize(exec.Result))
                        : null;

                    return Ok(new
                    {
                        transcript = transcript,
                        reply = replyText,
                        audioBase64 = (string?)null,
                        action = exec.Action,
                        shouldListenNext = exec.Action == "ORDER_CONFIRMATION_REQUIRED",
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = pendingNode
                    });
                }

                if (intent == "SUGGEST")
                {
                    var suggested = new List<object>();
                    var args = new JsonObject { ["tu_khoa"] = ai?["tu_khoa"]?.GetValue<string>() ?? "" };
                    var exec = ToolTimMon(args, sanPhams, suggested);
                    string replyText = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = replyText,
                        audioBase64 = (string?)null,
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = suggested
                    });
                }

                if (intent == "STAFF")
                {
                    var args = new JsonObject { ["noi_dung"] = ai?["noi_dung"]?.GetValue<string>() ?? transcript };
                    var exec = await ToolGoiNhanVien(args, resolvedMaBan);
                    string replyText = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = replyText,
                        audioBase64 = (string?)null,
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                if (intent == "PAYMENT")
                {
                    var exec = await ToolYeuCauThanhToan(new JsonObject(), resolvedMaBan);
                    string replyText = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
                    return Ok(new
                    {
                        transcript = transcript,
                        reply = replyText,
                        audioBase64 = (string?)null,
                        action = exec.Action,
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                string cleanReply = string.IsNullOrWhiteSpace(reply)
                    ? "Dạ Bé Phin AI nghe rõ rồi ạ. Bạn muốn gọi món gì để em lên đơn nhé?"
                    : Regex.Replace(reply, @"[*#_`]", "");

                return Ok(new
                {
                    transcript = transcript,
                    reply = cleanReply,
                    audioBase64 = (string?)null,
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while processing fast voice input.");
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

        private async Task<IActionResult> XuLyAiAgent(
            Ban? ban,
            int maBan,
            List<SanPham> sanPhams,
            string apiKey,
            string model,
            string textInput,
            bool isVoiceInput = false)
        {
            string tenBan = ban?.TenBan ?? $"Bàn {maBan:D2}";
            try
            {
                var suggestedItems = new List<object>();
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | DanhMuc='{s.DanhMuc?.TenDanhMuc}' | Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | Gia={s.DonGia:0}đ"));

                string systemPrompt = $@"Bạn là Bé Phin AI nhân viên ảo thân thiện, ấm áp của quán cà phê CoffeeHub, đang phục vụ khách tại {tenBan}.
Nhiệm vụ của bạn:
1. Tư vấn thực đơn, giải đáp đồ uống/bánh ngọt dựa ĐÚNG trên danh sách thực đơn đang bán bên dưới. Không bịa ra món ngoài thực đơn.
2. Khi khách hỏi gợi ý món theo nhu cầu, hãy gọi công cụ `tim_mon` với từ khóa phù hợp.
3. Khi khách yêu cầu đặt món cụ thể, hãy gọi công cụ `them_mon_vao_ban` để TẠO BẢN NHÁP chờ khách xác nhận. Món thuộc Loai='DoAn/Banh' không có size và không có đường/đá.
4. Khi khách cần gặp phục vụ, xin thêm nước lọc, khăn giấy, hãy gọi công cụ `goi_nhan_vien`.
5. Khi khách yêu cầu tính tiền hoặc thanh toán, hãy gọi công cụ `yeu_cau_thanh_toan`.
6. Trả lời bằng tiếng Việt ấm áp, tự nhiên, ngắn gọn (2 câu), không dùng markdown.

DANH SÁCH THỰC ĐƠN HIỆN CÓ:
{menuContext}";

                var toolsDeclaration = new JsonArray
                {
                    new JsonObject
                    {
                        ["functionDeclarations"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["name"] = "tim_mon",
                                ["description"] = "Tìm kiếm món đồ uống hoặc bánh ngọt trong thực đơn của quán để gợi ý cho khách.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món hoặc nhóm hương vị" }
                                    },
                                    ["required"] = new JsonArray { "tu_khoa" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "them_mon_vao_ban",
                                ["description"] = "Tạo bản nháp đặt món để khách kiểm tra và xác nhận.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["ma_san_pham"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Mã sản phẩm (MaSanPham)" },
                                        ["so_luong"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Số lượng khách đặt" },
                                        ["size"] = new JsonObject { ["type"] = "STRING", ["description"] = "S, M hoặc L" },
                                        ["ghi_chu"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tùy chọn đường, đá, topping" }
                                    },
                                    ["required"] = new JsonArray { "ma_san_pham", "so_luong" }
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
                string voiceToolReply = "";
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

                        (object Result, string Action) exec = fnName switch
                        {
                            "tim_mon" => ToolTimMon(args, sanPhams, suggestedItems),
                            "them_mon_vao_ban" => ToolTaoDonChoXacNhan(args, maBan, sanPhams, textInput, isVoiceInput),
                            "goi_nhan_vien" => await ToolGoiNhanVien(args, maBan),
                            "yeu_cau_thanh_toan" => await ToolYeuCauThanhToan(args, maBan),
                            _ => (new { status = "error", message = "Hàm không tồn tại" }, clientAction)
                        };

                        if (!string.IsNullOrEmpty(exec.Action) && exec.Action != "NONE")
                        {
                            clientAction = exec.Action;
                        }

                        if (exec.Action == "ORDER_CONFIRMATION_REQUIRED")
                        {
                            pendingOrder = JsonNode.Parse(JsonSerializer.Serialize(exec.Result));
                            voiceToolReply = BuildVoiceToolReply(exec.Action, exec.Result, tenBan);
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

                    if (!string.IsNullOrWhiteSpace(voiceToolReply) && clientAction == "ORDER_CONFIRMATION_REQUIRED")
                    {
                        return Ok(new
                        {
                            transcript = textInput,
                            reply = voiceToolReply,
                            audioBase64 = (string?)null,
                            action = clientAction,
                            shouldListenNext = true,
                            suggestedItems = suggestedItems,
                            pendingOrder = pendingOrder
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
                    finalReply = "Dạ mình đã tiếp nhận yêu cầu cho bạn rồi ạ! Bạn cần mình hỗ trợ thêm món gì nữa không?";
                }

                finalReply = Regex.Replace(finalReply, @"[*#_`]", "");

                return Ok(new
                {
                    transcript = textInput,
                    reply = finalReply,
                    audioBase64 = (string?)null,
                    action = clientAction,
                    shouldListenNext = clientAction == "ORDER_CONFIRMATION_REQUIRED",
                    suggestedItems = suggestedItems,
                    pendingOrder = pendingOrder
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error inside Gemini AI Agent.");
                return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
            }
        }

        private (object Result, string Action) ToolTimMon(JsonObject args, List<SanPham> sanPhams, List<object> suggestedItems)
        {
            string kw = (args["tu_khoa"]?.GetValue<string>() ?? "").ToLower().Trim();
            var matched = sanPhams
                .Where(s => string.IsNullOrEmpty(kw) || kw == "tất cả" || kw == "best seller"
                            || s.TenSanPham.ToLower().Contains(kw)
                            || (s.DanhMuc?.TenDanhMuc?.ToLower().Contains(kw) ?? false))
                .Take(3)
                .ToList();

            if (!matched.Any())
            {
                return (
                    new
                    {
                        found = 0,
                        message = "Không tìm thấy món khớp với từ khóa trong thực đơn đang bán."
                    },
                    "NONE");
            }

            foreach (var sp in matched)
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

            var result = new
            {
                found = matched.Count,
                items = matched.Select(s => new { s.MaSanPham, s.TenSanPham, Gia = s.DonGia })
            };
            return (result, "SUGGEST_ITEMS");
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

        private static bool TranscriptClearlyNamesProduct(
            string transcript,
            SanPham selectedProduct,
            List<SanPham> sanPhams)
        {
            string normalizedTranscript = NormalizeProductText(transcript);
            string selectedName = NormalizeProductText(selectedProduct.TenSanPham);

            if (string.IsNullOrWhiteSpace(normalizedTranscript) ||
                string.IsNullOrWhiteSpace(selectedName))
            {
                return false;
            }

            string paddedTranscript = " " + normalizedTranscript + " ";

            if (paddedTranscript.Contains(" " + selectedName + " ", StringComparison.Ordinal))
                return true;

            var stopWords = new HashSet<string>
            {
                "da", "nong", "sua", "tuoi", "size", "ly", "coc", "mot", "hai", "ba",
                "cho", "minh", "toi", "xin", "lay", "it", "khong", "duong", "nhieu"
            };

            var productTokens = selectedName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 2 && !stopWords.Contains(t))
                .ToList();

            if (productTokens.Count == 0)
                return false;

            int matchedTokens = productTokens.Count(t =>
                paddedTranscript.Contains(" " + t + " ", StringComparison.Ordinal));

            return matchedTokens >= Math.Max(1, (int)Math.Ceiling(productTokens.Count * 0.5));
        }

        private (object Result, string Action) ToolTaoDonChoXacNhan(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams,
            string transcript,
            bool isVoiceInput)
        {
            int maSp = args["ma_san_pham"]?.GetValue<int>() ?? 0;
            int soLuong = args["so_luong"]?.GetValue<int>() ?? 1;

            if (soLuong < 1 || soLuong > 20)
                return (new { success = false, message = "Số lượng mỗi lần đặt phải từ 1 đến 20. Bạn xác nhận lại số lượng nhé!" }, "NONE");

            var sp = sanPhams.FirstOrDefault(s => s.MaSanPham == maSp);
            if (sp == null)
                return (new { success = false, message = "Mình chưa tìm thấy đúng món đó trong thực đơn đang bán. Bạn nói lại tên món giúp mình nhé!" }, "NONE");

            if (isVoiceInput && !TranscriptClearlyNamesProduct(transcript, sp, sanPhams))
            {
                return (
                    new
                    {
                        success = false,
                        message = $"Mình nghe được câu: \"{transcript}\" nhưng chưa khớp chắc chắn với món {sp.TenSanPham} trong thực đơn. Bạn nói lại chính xác tên món nhé!"
                    },
                    "NONE");
            }

            bool isFood = LaMonAn(sp);
            string size = isFood ? "" : (args["size"]?.GetValue<string>() ?? "M").Trim().ToUpperInvariant();
            if (!isFood && size is not ("S" or "M" or "L"))
                return (new { success = false, message = "Size món chưa hợp lệ. Bạn chọn size S, M hoặc L nhé!" }, "NONE");

            string rawNote = (args["ghi_chu"]?.GetValue<string>() ?? "").Trim();
            string fullNote = isFood
                ? (string.IsNullOrWhiteSpace(rawNote) ? "Phục vụ ngay" : rawNote)
                : (string.IsNullOrWhiteSpace(rawNote) ? "Đường thường, Đá thường" : rawNote);

            ClearPendingOrdersForTable(maBan);

            string token = Guid.NewGuid().ToString("N");
            PendingRobotOrders[token] = new PendingRobotOrder(
                token, maBan, maSp, sp.TenSanPham, soLuong, size, fullNote, DateTime.UtcNow.AddMinutes(15));

            decimal estimatedUnitPrice = sp.DonGia + ((!isFood && size == "L") ? 10000 : 0);
            var result = new
            {
                success = true,
                confirmationRequired = true,
                token,
                maSanPham = sp.MaSanPham,
                tenSanPham = sp.TenSanPham,
                soLuong,
                size,
                ghiChu = fullNote,
                donGiaDuKien = estimatedUnitPrice,
                tongTienDuKien = estimatedUnitPrice * soLuong,
                expiresInSeconds = 180
            };

            return (result, "ORDER_CONFIRMATION_REQUIRED");
        }

        private async Task<(object Result, string Action)> ToolThemMonVaoBan(JsonObject args, int maBan, List<SanPham> sanPhams)
        {
            int maSp = args["ma_san_pham"]?.GetValue<int>() ?? 0;
            int soLuong = Math.Max(1, args["so_luong"]?.GetValue<int>() ?? 1);

            var sp = sanPhams.FirstOrDefault(s => s.MaSanPham == maSp);
            if (sp == null)
            {
                return (new { success = false, message = "Không tìm thấy sản phẩm trong thực đơn đang bán." }, "NONE");
            }

            var ban = await _context.Bans.FindAsync(maBan);
            if (ban == null) return (new { success = false, message = "Không tìm thấy bàn." }, "NONE");

            bool isFood = LaMonAn(sp);
            string size = isFood ? "" : (args["size"]?.GetValue<string>() ?? "M").ToUpper();
            string rawNote = args["ghi_chu"]?.GetValue<string>() ?? "";

            decimal phuThuSize = (!isFood && size == "L") ? 10000 : 0;
            decimal donGia = sp.DonGia + phuThuSize;
            string fullNote = isFood
                ? (string.IsNullOrWhiteSpace(rawNote) ? "Phục vụ ngay" : rawNote)
                : $"Size {size}, {(string.IsNullOrWhiteSpace(rawNote) ? "Đường thường, Đá thường" : rawNote)}";

            var hoaDon = await LayHoacTaoHoaDonBan(ban);
            await ThemHoacCongDonChiTietHoaDon(hoaDon.MaHoaDon, sp.MaSanPham, soLuong, donGia, fullNote);

            hoaDon.TongTien += donGia * soLuong;
            if (ban.TrangThai == "Trong") ban.TrangThai = "DangSuDung";
            await _context.SaveChangesAsync();

            string sizeTag = string.IsNullOrEmpty(size) ? "" : $" ({size})";
            await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, $"[Bé Phin AI] {ban.TenBan} vừa đặt {soLuong} {sp.TenSanPham}{sizeTag}!");
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            var result = new
            {
                success = true,
                tenSanPham = sp.TenSanPham,
                soLuong,
                size,
                ghiChu = fullNote,
                thanhTien = donGia * soLuong,
                tongHoaDonBan = hoaDon.TongTien
            };
            return (result, "ORDER_ADDED");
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