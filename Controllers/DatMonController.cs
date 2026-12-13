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
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };

        // Bản nháp đặt món lưu tạm theo từng phiên chờ xác nhận bằng giọng nói hoặc nút bấm (hết hạn sau 3 phút)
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

            if (string.IsNullOrWhiteSpace(configuredModel) ||
                configuredModel.StartsWith("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase))
            {
                return "gemini-3.8-flash";
            }

            return configuredModel;
        }

        private static bool IsWavFile(byte[] data)
        {
            return data.Length >= 44 &&
                   Encoding.ASCII.GetString(data, 0, 4) == "RIFF" &&
                   Encoding.ASCII.GetString(data, 8, 4) == "WAVE";
        }

        private const string VoiceTranscriptionModel = "gemini-transcribe-1";

        private static List<string> BuildCafeVocabulary(List<SanPham> sanPhams)
        {
            return sanPhams
                .Select(s => (s.TenSanPham ?? "").Trim())
                .Where(s => s.Length >= 2)
                .Concat(sanPhams
                    .Select(s => (s.DanhMuc?.TenDanhMuc ?? "").Trim())
                    .Where(s => s.Length >= 2))
                .Concat(new[]
                {
                    "bạc xỉu", "bạc xỉu ít đá", "cà phê sữa", "cà phê đen",
                    "espresso", "americano", "latte", "cappuccino", "matcha",
                    "trà đào", "trà đào cam sả", "trà sữa", "trân châu", "kem cheese",
                    "ít đường", "ít đá", "không đường", "size S", "size M", "size L",
                    "đúng", "đúng rồi", "chốt đơn", "gửi đi", "không đúng", "đổi lại"
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(100)
                .ToList();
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

        // Endpoint phát giọng nói tiếng Việt dự phòng cho trình duyệt không có sẵn giọng Neural
       // Endpoint phát giọng nói Neural tiếng Việt ấm áp tự nhiên (vi-VN-HoaiMyNeural)
        [HttpGet]
       // Endpoint phát giọng nói AI ấm áp tự nhiên dùng trực tiếp Gemini TTS
        [HttpGet]
        public async Task<IActionResult> Speak([FromQuery] string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return BadRequest();

            string cleanText = Regex.Replace(text, @"[*_#`~""“”]", "").Trim();
            if (cleanText.Length > 450)
                cleanText = cleanText.Substring(0, 450);

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            if (string.IsNullOrWhiteSpace(apiKey))
                return StatusCode(503);

            try
            {
                // Dùng Gemini TTS giọng nữ ấm áp (Aoede / Kore)
                string url = $"https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash-preview-tts:generateContent?key={Uri.EscapeDataString(apiKey)}";

                var payload = new JsonObject
                {
                    ["contents"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["parts"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["text"] = $"Đọc câu tiếng Việt sau bằng giọng nữ nhân viên quán cà phê nhẹ nhàng, ấm áp, tự nhiên: {cleanText}"
                                }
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
                    return StatusCode((int)res.StatusCode);
                }

                var doc = JsonNode.Parse(await res.Content.ReadAsStringAsync());
                var inlineData = doc?["candidates"]?[0]?["content"]?["parts"]?[0]?["inlineData"];
                string? base64Audio = inlineData?["data"]?.GetValue<string>();
                string mimeType = inlineData?["mimeType"]?.GetValue<string>() ?? "audio/L16;rate=24000";

                if (string.IsNullOrWhiteSpace(base64Audio))
                    return StatusCode(502);

                byte[] rawBytes = Convert.FromBase64String(base64Audio);

                // Gemini trả về PCM 24kHz 16-bit mono -> bọc header WAV 44 bytes để trình duyệt phát trực tiếp
                if (mimeType.Contains("L16", StringComparison.OrdinalIgnoreCase) || mimeType.Contains("pcm", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] wavBytes = WrapPcmToWav(rawBytes, 24000, 1, 16);
                    return File(wavBytes, "audio/wav");
                }

                return File(rawBytes, mimeType);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gemini TTS failed.");
                return StatusCode(503);
            }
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
            writer.Write((short)1); // PCM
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

        private async Task<string> TranscribeVietnameseAudioAsync(
            byte[] audioBytes,
            List<SanPham> sanPhams,
            string apiKey)
        {
            string uploadStartUrl =
                "https://generativelanguage.googleapis.com/upload/v1beta/files?key=" +
                Uri.EscapeDataString(apiKey);

            using var startRequest = new HttpRequestMessage(HttpMethod.Post, uploadStartUrl);
            startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
            startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "start");
            startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Length", audioBytes.Length.ToString(CultureInfo.InvariantCulture));
            startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Header-Content-Type", "audio/wav");
            startRequest.Content = new StringContent(
                new JsonObject
                {
                    ["file"] = new JsonObject
                    {
                        ["display_name"] = "coffeeagent-voice-" + Guid.NewGuid().ToString("N") + ".wav"
                    }
                }.ToJsonString(),
                Encoding.UTF8,
                "application/json");

            using var startResponse = await _httpClient.SendAsync(startRequest);
            string startRaw = await startResponse.Content.ReadAsStringAsync();

            if (!startResponse.IsSuccessStatusCode)
                throw new HttpRequestException($"Gemini file upload start returned HTTP {(int)startResponse.StatusCode}: {startRaw}");

            if (!startResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var uploadUrlValues))
                throw new HttpRequestException("Gemini Files API không trả về URL tải tệp lên.");

            string? uploadUrl = uploadUrlValues.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(uploadUrl))
                throw new HttpRequestException("Gemini Files API trả về upload URL rỗng.");

            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, uploadUrl);
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Offset", "0");
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "upload, finalize");
            uploadRequest.Content = new ByteArrayContent(audioBytes);
            uploadRequest.Content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("audio/wav");

            using var fileUploadResponse = await _httpClient.SendAsync(uploadRequest);
            string fileUploadRaw = await fileUploadResponse.Content.ReadAsStringAsync();

            if (!fileUploadResponse.IsSuccessStatusCode)
                throw new HttpRequestException($"Gemini audio file upload returned HTTP {(int)fileUploadResponse.StatusCode}: {fileUploadRaw}");

            JsonNode? fileInfo = JsonNode.Parse(fileUploadRaw);
            string? fileUri = fileInfo?["file"]?["uri"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(fileUri))
                throw new HttpRequestException("Gemini Files API không trả về file URI.");

            var customVocabulary = new JsonArray();
            foreach (string term in BuildCafeVocabulary(sanPhams))
                customVocabulary.Add(term);

            var interactionPayload = new JsonObject
            {
                ["model"] = VoiceTranscriptionModel,
                ["input"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "audio",
                        ["uri"] = fileUri,
                        ["mime_type"] = "audio/wav"
                    }
                },
                ["generation_config"] = new JsonObject
                {
                    ["transcription_config"] = new JsonObject
                    {
                        ["language_codes"] = new JsonArray { "vi-VN" },
                        ["custom_vocabulary"] = customVocabulary,
                        ["mode"] = new JsonObject { ["type"] = "verbatim" }
                    }
                }
            };

            using var interactionRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "https://generativelanguage.googleapis.com/v1beta/interactions");
            interactionRequest.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
            interactionRequest.Content = new StringContent(
                interactionPayload.ToJsonString(),
                Encoding.UTF8,
                "application/json");

            using var interactionResponse = await _httpClient.SendAsync(interactionRequest);
            string interactionRaw = await interactionResponse.Content.ReadAsStringAsync();

            if (!interactionResponse.IsSuccessStatusCode)
                throw new HttpRequestException($"Gemini Transcribe 1 returned HTTP {(int)interactionResponse.StatusCode}: {interactionRaw}");

            JsonNode? interactionDoc = JsonNode.Parse(interactionRaw);
            var transcriptParts = new List<string>();

            if (interactionDoc?["outputs"] is JsonArray outputs)
            {
                foreach (var output in outputs)
                {
                    if (string.Equals(output?["type"]?.GetValue<string>(), "text", StringComparison.OrdinalIgnoreCase))
                    {
                        string? text = output?["text"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(text))
                            transcriptParts.Add(text.Trim());
                    }
                }
            }

            if (transcriptParts.Count == 0 && interactionDoc?["steps"] is JsonArray steps)
            {
                foreach (var step in steps)
                {
                    if (!string.Equals(step?["type"]?.GetValue<string>(), "model_output", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (step?["content"] is not JsonArray contentParts)
                        continue;

                    foreach (var contentPart in contentParts)
                    {
                        if (string.Equals(contentPart?["type"]?.GetValue<string>(), "text", StringComparison.OrdinalIgnoreCase))
                        {
                            string? text = contentPart?["text"]?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(text))
                                transcriptParts.Add(text.Trim());
                        }
                    }
                }
            }

            string transcript = Regex.Replace(string.Join(" ", transcriptParts), @"\s+", " ").Trim();

            if (string.IsNullOrWhiteSpace(transcript))
            {
                string fallbackModel = GetGeminiModel();
                string fallbackUrl = $"https://generativelanguage.googleapis.com/v1beta/models/{fallbackModel}:generateContent?key={Uri.EscapeDataString(apiKey)}";
                string menuWords = string.Join(", ", BuildCafeVocabulary(sanPhams));

                var fallbackPayload = new JsonObject
                {
                    ["contents"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["role"] = "user",
                            ["parts"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["inline_data"] = new JsonObject
                                    {
                                        ["mime_type"] = "audio/wav",
                                        ["data"] = Convert.ToBase64String(audioBytes)
                                    }
                                },
                                new JsonObject
                                {
                                    ["text"] = $"Chép lại chính xác câu tiếng Việt khách nói trong âm thanh này (từ vựng quán cà phê: {menuWords}). Chỉ trả về đúng câu nói, không giải thích. Nếu chỉ có tiếng ồn/im lặng thì trả về rỗng."
                                }
                            }
                        }
                    },
                    ["generationConfig"] = new JsonObject { ["temperature"] = 0.0 }
                };

                using var fbRes = await _httpClient.PostAsync(fallbackUrl, new StringContent(fallbackPayload.ToJsonString(), Encoding.UTF8, "application/json"));
                string fbRaw = await fbRes.Content.ReadAsStringAsync();

                if (fbRes.IsSuccessStatusCode)
                {
                    var fbDoc = JsonNode.Parse(fbRaw);
                    transcript = (fbDoc?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "").Trim();
                }
            }

            return transcript;
        }

        private static string BuildVoiceToolReply(string action, object result)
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
                "ORDER_ADDED" => BuildOrderAddedReply(node),
                "ORDER_CONFIRMATION_REQUIRED" => BuildOrderConfirmationReply(node),
                "STAFF_CALLED" => "Dạ vâng, mình đã báo nhân viên phục vụ đến bàn của bạn ngay rồi ạ!",
                "OPEN_PAYMENT" => "Dạ vâng, mình đã gửi yêu cầu thanh toán tới thu ngân rồi ạ. Bạn đợi nhân viên hỗ trợ trong giây lát nhé!",
                "SUGGEST_ITEMS" => "Dạ, quán mình có mấy món này rất được ưa chuộng. Bạn xem gợi ý bên dưới hoặc nói tên món mình thích để mình lên đơn nhé!",
                _ => "Dạ, mình đã tiếp nhận yêu cầu của bạn. Bạn cần mình hỗ trợ thêm gì không ạ?"
            };
        }

        private static string BuildOrderConfirmationReply(JsonNode? node)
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

            return $"Dạ vâng, mình ghi nhận {quantity} {name}{sizeText}{noteText}. Đúng món này để mình gửi xuống quầy pha chế luôn bạn nhé?";
        }

        private static string BuildOrderAddedReply(JsonNode? node)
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

            return $"Dạ vâng, mình đã chuyển {quantity} {name}{sizeText} thẳng xuống quầy pha chế rồi ạ. Bạn muốn gọi thêm món gì nữa không?";
        }

        // 1. Mở trang đặt món từ QR: /DatMon?maBan=1&token=...
        public async Task<IActionResult> Index(int? maBan, string? token)
        {
            Ban? ban = null;
            if (maBan.HasValue)
            {
                ban = await _context.Bans.FindAsync(maBan.Value);
            }
            if (ban == null)
            {
                ban = await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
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

            await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, $"Bàn {ban.TenBan} vừa đặt {req.Items.Sum(x => x.SoLuong)} món mới!");
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return Ok(new { success = true, maHoaDon = hoaDon.MaHoaDon, tongTien = hoaDon.TongTien });
        }

        // 3. API AI AGENT ROBOT BARISTA (Tin nhắn văn bản)
        [HttpPost]
        public async Task<IActionResult> TuVanRobot([FromBody] RobotChatRequest req)
        {
            string msg = (req?.TinNhan ?? "").Trim();
            if (string.IsNullOrEmpty(msg))
            {
                return Ok(new
                {
                    reply = "Dạ chào bạn! Bạn muốn dùng đồ uống gì hôm nay để mình tư vấn hoặc lên đơn giúp bạn nhé?",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = await _context.Bans.FindAsync(req!.MaBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int maBan = ban?.MaBan ?? 1;

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

            // Kiểm tra nếu đang có bản nháp chờ xác nhận trên bàn này và khách gõ "Đúng" hoặc "Không"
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
                    return Ok(new
                    {
                        transcript = msg,
                        reply = "Dạ không sao ạ, mình đã hủy món vừa rồi. Bạn muốn đổi sang món gì thì nói hoặc nhắn lại giúp mình nhé!",
                        action = "NONE",
                        shouldListenNext = true,
                        suggestedItems = Array.Empty<object>(),
                        pendingOrder = (object?)null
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

        // API xác nhận bản nháp đặt món (gọi từ nút bấm hoặc xác nhận giọng nói)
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
                return BadRequest(new { success = false, reply = "Đơn này đã được xử lý trước đó rồi ạ.", action = "NONE" });
            }

            if (!sanPhams.Any(s => s.MaSanPham == removedDraft.MaSanPham))
            {
                return BadRequest(new { success = false, reply = "Món này hiện tạm hết hàng. Bạn chọn món khác giúp mình nhé!", action = "NONE" });
            }

            var args = new JsonObject
            {
                ["ma_san_pham"] = removedDraft.MaSanPham,
                ["so_luong"] = removedDraft.SoLuong,
                ["size"] = removedDraft.Size,
                ["ghi_chu"] = removedDraft.GhiChu
            };

            var result = await ToolThemMonVaoBan(args, removedDraft.MaBan, sanPhams);
            bool added = result.Action == "ORDER_ADDED";

            return StatusCode(added ? 200 : 400, new
            {
                success = added,
                transcript = transcript,
                reply = BuildVoiceToolReply(result.Action, result.Result),
                action = result.Action,
                shouldListenNext = false,
                suggestedItems = Array.Empty<object>(),
                pendingOrder = (object?)null
            });
        }

        // Hủy bản nháp nếu khách chọn "Không đúng, sửa lại"
        [HttpPost]
        public IActionResult HuyDonChoXacNhan([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req != null)
            {
                if (!string.IsNullOrWhiteSpace(req.Token))
                    PendingRobotOrders.TryRemove(req.Token, out _);
                ClearPendingOrdersForTable(req.MaBan);
            }

            return Ok(new
            {
                success = true,
                reply = "Dạ không sao ạ, mình chưa thêm món vào đơn. Bạn nói lại món muốn gọi giúp mình nhé!",
                action = "NONE",
                shouldListenNext = true,
                suggestedItems = Array.Empty<object>()
            });
        }

        [HttpPost]
        [RequestSizeLimit(12 * 1024 * 1024)]
        public async Task<IActionResult> TuVanRobotGiongNoi(
            [FromForm] IFormFile? audio,
            [FromForm] int maBan)
        {
            if (audio == null || audio.Length == 0)
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Dạ mình chưa nhận được âm thanh. Bạn chạm vào mình và nói lại nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            if (audio.Length > 10 * 1024 * 1024)
            {
                return BadRequest(new
                {
                    transcript = "",
                    reply = "Đoạn ghi âm hơi dài. Bạn nói ngắn gọn hơn giúp mình nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = await _context.Bans.FindAsync(maBan)
                      ?? await _context.Bans.OrderBy(b => b.MaBan).FirstOrDefaultAsync();
            int resolvedMaBan = ban?.MaBan ?? 1;

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            string model = GetGeminiModel();

            if (string.IsNullOrWhiteSpace(apiKey) ||
                apiKey.Contains("DÁN_GEMINI", StringComparison.OrdinalIgnoreCase))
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

                string transcript = await TranscribeVietnameseAudioAsync(audioBytes, sanPhams, apiKey);

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    var existingDraft = GetActivePendingOrderForTable(resolvedMaBan);
                    return Ok(new
                    {
                        transcript = "",
                        reply = existingDraft != null
                            ? $"Mình chưa nghe rõ câu trả lời. Nếu đúng món {existingDraft.TenSanPham} thì bạn nói Đúng giúp mình nhé!"
                            : "Dạ mình chưa nghe rõ lời bạn. Bạn nói gần micro hơn và thử lại nhé!",
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

                // Kiểm tra phản hồi xác nhận rảnh tay ("Đúng" / "Không") ngay khi đang có món chờ xác nhận
                var pendingDraft = GetActivePendingOrderForTable(resolvedMaBan);
                if (pendingDraft != null)
                {
                    if (IsAffirmativeSpeech(transcript))
                    {
                        return await ThucThiChotDonBanNhap(pendingDraft, sanPhams, transcript);
                    }

                    if (IsNegativeSpeech(transcript))
                    {
                        ClearPendingOrdersForTable(resolvedMaBan);
                        return Ok(new
                        {
                            transcript = transcript,
                            reply = "Dạ không sao ạ, mình đã hủy món vừa rồi. Bạn muốn gọi món gì thì nói lại giúp mình nhé!",
                            action = "NONE",
                            shouldListenNext = true,
                            suggestedItems = Array.Empty<object>(),
                            pendingOrder = (object?)null
                        });
                    }
                }

                return await XuLyAiAgent(
                    ban,
                    resolvedMaBan,
                    sanPhams,
                    apiKey,
                    model,
                    textInput: transcript,
                    isVoiceInput: true);
            }
            catch (TaskCanceledException)
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Nhận diện giọng nói đang mất nhiều thời gian. Bạn thử nói câu ngắn hơn nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (HttpRequestException)
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Mình chưa kết nối được dịch vụ nhận diện giọng nói. Bạn thử lại sau nhé!",
                    action = "NONE",
                    shouldListenNext = false,
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while processing voice input.");
                return Ok(new
                {
                    transcript = "",
                    reply = "Có lỗi khi nhận diện âm thanh. Bạn thử lại hoặc nhập tin nhắn bên dưới nhé!",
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
            try
            {
                var suggestedItems = new List<object>();
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | DanhMuc='{s.DanhMuc?.TenDanhMuc}' | Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | Gia={s.DonGia:0}đ"));

                string voiceRules = isVoiceInput
                    ? @"7. Nội dung người dùng gửi đã được chuyển thành văn bản bởi mô hình nhận diện giọng nói. Hãy coi chính văn bản người dùng là nguồn sự thật; không tự diễn giải lại thành tên món khác.
8. Nếu văn bản không có tên món rõ ràng, hoặc không khớp chắc chắn với thực đơn, KHÔNG gọi công cụ đặt món. Hãy hỏi khách nói lại tên món ngắn gọn.
9. Chỉ gọi `tim_mon` khi khách thực sự yêu cầu tư vấn hoặc gợi ý món. Nếu khách yêu cầu đặt món, chỉ tạo bản nháp bằng `them_mon_vao_ban`; công cụ này KHÔNG ghi món vào hóa đơn.
10. Tuyệt đối không tự thay món khách yêu cầu bằng món khác.
11. Sau khi tạo bản nháp, đọc lại đúng tên món, số lượng, cỡ (cỡ nhỏ/vừa/lớn) và hỏi ngắn gọn để khách chỉ cần nói ""Đúng"" là hệ thống tự chuyển đơn xuống quầy."
                    : "";

                string systemPrompt = $@"Bạn là Robot Barista nhân viên ảo thân thiện, ấm áp của quán cà phê CoffeeHub, đang phục vụ khách tại {ban?.TenBan ?? "Bàn 01"}.
Nhiệm vụ của bạn:
1. Tư vấn thực đơn, giải đáp đồ uống/bánh ngọt dựa ĐÚNG trên danh sách thực đơn đang bán bên dưới. Không bịa ra món ngoài thực đơn.
2. Khi khách hỏi gợi ý món theo nhu cầu (tỉnh táo, ít ngọt, giải nhiệt, bán chạy...), hãy gọi công cụ `tim_mon` với từ khóa phù hợp.
3. Khi khách yêu cầu đặt món cụ thể (ví dụ: 'cho mình 1 bạc xỉu ít đá', 'đặt 2 trà đào size L', 'cho 1 bánh tiramisu'), hãy gọi công cụ `them_mon_vao_ban` để TẠO BẢN NHÁP chờ khách xác nhận. Món thuộc Loai='DoAn/Banh' không có size và không có đường/đá.
4. Khi khách cần gặp phục vụ, xin thêm nước lọc, khăn giấy, đá..., hãy gọi công cụ `goi_nhan_vien`.
5. Khi khách yêu cầu tính tiền hoặc thanh toán, hãy gọi công cụ `yeu_cau_thanh_toan`.
6. Trả lời bằng tiếng Việt ấm áp, tự nhiên như người thật, ngắn gọn (2 câu), có dấu phẩy/chấm hợp lý để giọng đọc truyền cảm (không dùng ký tự markdown như ** hay #).
{voiceRules}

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
                                        ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món hoặc nhóm hương vị (ví dụ: cà phê, trà, bạc xỉu, bánh, tất cả)" }
                                    },
                                    ["required"] = new JsonArray { "tu_khoa" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "them_mon_vao_ban",
                                ["description"] = "Tạo bản nháp đặt món để khách kiểm tra và xác nhận. KHÔNG ghi vào hóa đơn; chỉ lưu khi khách xác nhận.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["ma_san_pham"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Mã sản phẩm (MaSanPham) trong thực đơn" },
                                        ["so_luong"] = new JsonObject { ["type"] = "INTEGER", ["description"] = "Số lượng khách đặt (mặc định 1)" },
                                        ["size"] = new JsonObject { ["type"] = "STRING", ["description"] = "Kích cỡ ly cho đồ uống: S, M hoặc L (để trống nếu là bánh/đồ ăn)" },
                                        ["ghi_chu"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tùy chọn đường, đá, topping cho đồ uống hoặc cách phục vụ cho bánh" }
                                    },
                                    ["required"] = new JsonArray { "ma_san_pham", "so_luong" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "goi_nhan_vien",
                                ["description"] = "Gửi yêu cầu gọi nhân viên phục vụ ra bàn hoặc xin thêm nước lọc, khăn giấy, dụng cụ.",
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
                                        ["phuong_thuc"] = new JsonObject { ["type"] = "STRING", ["description"] = "Phương thức khách muốn thanh toán nếu có" }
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
                string voiceTranscript = isVoiceInput ? textInput : "";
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
                        ["tools"] = JsonNode.Parse(toolsDeclaration.ToJsonString()),
                        ["generationConfig"] = new JsonObject
                        {
                            ["thinkingConfig"] = new JsonObject
                            {
                                ["thinkingLevel"] = "LOW"
                            }
                        }
                    };

                    var httpRes = await _httpClient.PostAsync(endpoint, new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
                    string rawJson = await httpRes.Content.ReadAsStringAsync();

                    if (!httpRes.IsSuccessStatusCode)
                    {
                        if (isVoiceInput)
                        {
                            return Ok(new
                            {
                                transcript = "",
                                reply = "Dạ đường truyền tới trợ lý đang hơi chậm một chút. Bạn thử nói lại giúp mình nhé!",
                                action = "NONE",
                                shouldListenNext = false,
                                suggestedItems = Array.Empty<object>()
                            });
                        }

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
                            voiceToolReply = BuildVoiceToolReply(exec.Action, exec.Result);
                        }

                        if (isVoiceInput && fnName == "them_mon_vao_ban")
                        {
                            voiceToolReply = BuildVoiceToolReply(exec.Action, exec.Result);
                        }
                        else if (isVoiceInput && !string.IsNullOrEmpty(exec.Action) && exec.Action != "NONE")
                        {
                            voiceToolReply = BuildVoiceToolReply(exec.Action, exec.Result);
                        }
                        else if (isVoiceInput && fnName == "tim_mon")
                        {
                            voiceToolReply = "Dạ, mình chưa tìm thấy món khớp chính xác với yêu cầu. Bạn nói rõ tên món giúp mình nhé!";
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

                    if (!string.IsNullOrWhiteSpace(voiceToolReply) &&
                        (isVoiceInput || clientAction == "ORDER_CONFIRMATION_REQUIRED"))
                    {
                        return Ok(new
                        {
                            transcript = voiceTranscript,
                            reply = voiceToolReply,
                            action = clientAction,
                            shouldListenNext = clientAction == "ORDER_CONFIRMATION_REQUIRED",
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
                    transcript = isVoiceInput ? voiceTranscript : textInput,
                    reply = finalReply,
                    action = clientAction,
                    shouldListenNext = clientAction == "ORDER_CONFIRMATION_REQUIRED",
                    suggestedItems = suggestedItems,
                    pendingOrder = pendingOrder
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error inside Gemini AI Agent.");

                if (isVoiceInput)
                {
                    return Ok(new
                    {
                        transcript = "",
                        reply = "Dạ mình gặp chút trục trặc khi xử lý yêu cầu. Bạn thử nói lại giúp mình nhé!",
                        action = "NONE",
                        shouldListenNext = false,
                        suggestedItems = Array.Empty<object>()
                    });
                }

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
            if (!paddedTranscript.Contains(" " + selectedName + " ", StringComparison.Ordinal))
                return false;

            var namesMentioned = sanPhams
                .Select(product => NormalizeProductText(product.TenSanPham))
                .Where(name =>
                    !string.IsNullOrWhiteSpace(name) &&
                    paddedTranscript.Contains(" " + name + " ", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (namesMentioned.Count == 0)
                return false;

            int longestNameLength = namesMentioned.Max(name => name.Length);
            var longestNames = namesMentioned
                .Where(name => name.Length == longestNameLength)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            return longestNames.Count == 1 &&
                   string.Equals(longestNames[0], selectedName, StringComparison.Ordinal);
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
                token, maBan, maSp, sp.TenSanPham, soLuong, size, fullNote, DateTime.UtcNow.AddMinutes(3));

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
            await _hubContext.Clients.All.SendAsync("NhanDonMoi", ban.TenBan, $"[Robot AI] Bàn {ban.TenBan} vừa đặt {soLuong} {sp.TenSanPham}{sizeTag}!");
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
                NoiDung = $"[Robot AI] {ban.TenBan}: {noiDung}",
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

            string noiDung = $"[Robot AI] {ban.TenBan} yêu cầu thanh toán ({phuongThuc}) - Tổng: {(hoaDon?.TongTien ?? 0):N0}đ";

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