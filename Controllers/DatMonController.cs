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

        // Bản nháp đặt món chỉ được lưu tạm trên server, chưa ghi vào hóa đơn.
        // Token dùng một lần và tự hết hạn sau 3 phút.
        private sealed record PendingRobotOrder(int MaBan, int MaSanPham, int SoLuong, string Size, string GhiChu, DateTime ExpiresAt);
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

        // Gemini 2.5 Flash đã qua mốc retirement được công bố.
        // Nếu appsettings vẫn còn cấu hình model cũ, tự chuyển sang model hiện hành.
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

        // Dedicated speech-to-text model. This model uses the Interactions API,
        // not the generateContent endpoint.
        private const string VoiceTranscriptionModel = "gemini-transcribe-1";

        private static List<string> BuildCafeVocabulary(List<SanPham> sanPhams)
        {
            // Use actual menu names as custom vocabulary to bias recognition toward cafe terms.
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
                    "trà đào", "trà sữa", "trân châu", "kem cheese", "ít đường",
                    "ít đá", "không đường", "size S", "size M", "size L"
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(100)
                .ToList();
        }

        private async Task<string> TranscribeVietnameseAudioAsync(
            byte[] audioBytes,
            List<SanPham> sanPhams,
            string apiKey)
        {
            // Gemini Transcribe 1's documented REST flow is:
            // Files API resumable upload -> Interactions API -> outputs[] / steps[].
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

            var uploadStartTimer = System.Diagnostics.Stopwatch.StartNew();
            using var startResponse = await _httpClient.SendAsync(startRequest);
            string startRaw = await startResponse.Content.ReadAsStringAsync();
            uploadStartTimer.Stop();

            if (!startResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Gemini file upload start failed. HTTP={StatusCode}, DurationMs={DurationMs}, Response={Response}",
                    (int)startResponse.StatusCode,
                    uploadStartTimer.ElapsedMilliseconds,
                    startRaw);
                throw new HttpRequestException(
                    $"Gemini file upload start returned HTTP {(int)startResponse.StatusCode}: {startRaw}");
            }

            if (!startResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var uploadUrlValues))
            {
                _logger.LogWarning("Gemini file upload start did not return X-Goog-Upload-URL. Response={Response}", startRaw);
                throw new HttpRequestException("Gemini Files API không trả về URL tải tệp lên.");
            }

            string? uploadUrl = uploadUrlValues.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(uploadUrl))
                throw new HttpRequestException("Gemini Files API trả về upload URL rỗng.");

            using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, uploadUrl);
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Offset", "0");
            uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "upload, finalize");
            uploadRequest.Content = new ByteArrayContent(audioBytes);
            uploadRequest.Content.Headers.ContentType =
                System.Net.Http.Headers.MediaTypeHeaderValue.Parse("audio/wav");

            var fileUploadTimer = System.Diagnostics.Stopwatch.StartNew();
            using var fileUploadResponse = await _httpClient.SendAsync(uploadRequest);
            string fileUploadRaw = await fileUploadResponse.Content.ReadAsStringAsync();
            fileUploadTimer.Stop();

            if (!fileUploadResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Gemini audio file upload failed. HTTP={StatusCode}, DurationMs={DurationMs}, Response={Response}",
                    (int)fileUploadResponse.StatusCode,
                    fileUploadTimer.ElapsedMilliseconds,
                    fileUploadRaw);
                throw new HttpRequestException(
                    $"Gemini audio file upload returned HTTP {(int)fileUploadResponse.StatusCode}: {fileUploadRaw}");
            }

            JsonNode? fileInfo;
            try
            {
                fileInfo = JsonNode.Parse(fileUploadRaw);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Gemini Files API returned invalid JSON. Response={Response}", fileUploadRaw);
                throw;
            }

            string? fileUri = fileInfo?["file"]?["uri"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(fileUri))
            {
                _logger.LogWarning("Gemini Files API response did not contain file.uri. Response={Response}", fileUploadRaw);
                throw new HttpRequestException("Gemini Files API không trả về file URI.");
            }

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

            var transcriptionTimer = System.Diagnostics.Stopwatch.StartNew();
            using var interactionResponse = await _httpClient.SendAsync(interactionRequest);
            string interactionRaw = await interactionResponse.Content.ReadAsStringAsync();
            transcriptionTimer.Stop();

            _logger.LogInformation(
                "Gemini Transcribe 1 completed. Model={Model}, HTTP={StatusCode}, DurationMs={DurationMs}, AudioBytes={AudioBytes}, VocabularyCount={VocabularyCount}",
                VoiceTranscriptionModel,
                (int)interactionResponse.StatusCode,
                transcriptionTimer.ElapsedMilliseconds,
                audioBytes.Length,
                customVocabulary.Count);

            if (!interactionResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Gemini Transcribe 1 request failed. HTTP={StatusCode}. Response={Response}",
                    (int)interactionResponse.StatusCode,
                    interactionRaw);
                throw new HttpRequestException(
                    $"Gemini Transcribe 1 returned HTTP {(int)interactionResponse.StatusCode}: {interactionRaw}");
            }

            JsonNode? interactionDoc;
            try
            {
                interactionDoc = JsonNode.Parse(interactionRaw);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Gemini Interactions API returned invalid JSON. Response={Response}", interactionRaw);
                throw;
            }

            string status = interactionDoc?["status"]?.GetValue<string>() ?? "";
            var transcriptParts = new List<string>();

            // 1. Đọc từ mảng outputs (chuẩn Interactions API)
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

            // 2. Đọc thêm từ mảng steps nếu có
            if (transcriptParts.Count == 0 && interactionDoc?["steps"] is JsonArray steps)
            {
                foreach (var step in steps)
                {
                    if (!string.Equals(
                        step?["type"]?.GetValue<string>(),
                        "model_output",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (step?["content"] is not JsonArray contentParts)
                        continue;

                    foreach (var contentPart in contentParts)
                    {
                        if (string.Equals(
                            contentPart?["type"]?.GetValue<string>(),
                            "text",
                            StringComparison.OrdinalIgnoreCase))
                        {
                            string? text = contentPart?["text"]?.GetValue<string>();
                            if (!string.IsNullOrWhiteSpace(text))
                                transcriptParts.Add(text.Trim());
                        }
                    }
                }
            }

            string transcript = Regex.Replace(
                string.Join(" ", transcriptParts),
                @"\s+",
                " ").Trim();

            // 3. Dự phòng: Nếu gemini-transcribe-1 trả 0 token (do mic quá nhỏ/nhiễu), nhờ AgentModel nghe trực tiếp inline_data
            if (string.IsNullOrWhiteSpace(transcript))
            {
                _logger.LogWarning(
                    "Gemini Transcribe 1 returned no text. Falling back to multimodal model. Status={Status}, Response={Response}",
                    status,
                    interactionRaw);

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
                else
                {
                    _logger.LogWarning("Fallback multimodal STT failed. HTTP={StatusCode}, Response={Response}", (int)fbRes.StatusCode, fbRaw);
                }
            }

            if (!string.IsNullOrWhiteSpace(transcript))
            {
                _logger.LogInformation(
                    "Voice transcript received. Length={TranscriptLength}, Transcript={Transcript}",
                    transcript.Length,
                    transcript);
            }

            return transcript;
        }

        // Tạo phản hồi ngắn ngay trên server sau khi công cụ nghiệp vụ đã chạy.
        // Với yêu cầu thoại, cách này tránh phải gọi Gemini thêm một lượt chỉ để diễn đạt lại kết quả.
        private static string BuildVoiceToolReply(string action, object result)
        {
            JsonNode? node = null;

            try
            {
                node = JsonNode.Parse(JsonSerializer.Serialize(result));
            }
            catch
            {
                // Dùng câu trả lời mặc định nếu không đọc được kết quả tool.
            }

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
                "STAFF_CALLED" => "Dạ, mình đã gửi yêu cầu gọi nhân viên đến bàn của bạn rồi ạ!",
                "OPEN_PAYMENT" => "Dạ, mình đã gửi yêu cầu thanh toán đến thu ngân rồi ạ. Bạn chờ nhân viên hỗ trợ nhé!",
                "SUGGEST_ITEMS" => "Dạ, mình đã tìm một số món phù hợp. Bạn xem các gợi ý bên dưới và chọn món mình thích nhé!",
                _ => "Dạ, mình đã tiếp nhận yêu cầu của bạn. Bạn cần mình hỗ trợ thêm gì không ạ?"
            };
        }

        private static string BuildOrderConfirmationReply(JsonNode? node)
        {
            string name = node?["tenSanPham"]?.GetValue<string>() ?? "món bạn chọn";
            int quantity = node?["soLuong"]?.GetValue<int>() ?? 1;
            string size = node?["size"]?.GetValue<string>() ?? "";
            string note = node?["ghiChu"]?.GetValue<string>() ?? "";
            string sizeText = string.IsNullOrWhiteSpace(size) ? "" : $" size {size}";
            string noteText = string.IsNullOrWhiteSpace(note) ? "" : $", {note}";
            return $"Dạ, mình nghe bạn muốn đặt {quantity} {name}{sizeText}{noteText}. Bạn kiểm tra lại và nhấn Đúng, thêm vào đơn nếu thông tin đã chính xác nhé!";
        }

        private static string BuildOrderAddedReply(JsonNode? node)
        {
            string name = node?["tenSanPham"]?.GetValue<string>() ?? "món bạn chọn";
            int quantity = node?["soLuong"]?.GetValue<int>() ?? 1;
            string size = node?["size"]?.GetValue<string>() ?? "";
            string sizeText = string.IsNullOrWhiteSpace(size) ? "" : $" size {size}";

            return $"Dạ, mình đã thêm {quantity} {name}{sizeText} vào hóa đơn bàn rồi ạ. Bạn cần gọi thêm món gì không?";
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
                    reply = "Chào bạn! Bạn muốn dùng đồ uống gì hôm nay để mình tư vấn hoặc đặt giúp bạn nhé?",
                    action = "NONE",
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

            string apiKey = _config["Gemini:ApiKey"] ?? "";
            string model = GetGeminiModel();

            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI"))
            {
                return await XuLyDuPhongKhongCoKey(msg, maBan, sanPhams);
            }

            return await XuLyAiAgent(ban, maBan, sanPhams, apiKey, model, textInput: msg);
        }

        // API xác nhận bản nháp đặt món. Chỉ endpoint này mới ghi món vào hóa đơn.
        [HttpPost]
        public async Task<IActionResult> XacNhanDonRobot([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Token))
                return BadRequest(new { success = false, reply = "Không tìm thấy đơn cần xác nhận.", action = "NONE" });

            if (!PendingRobotOrders.TryGetValue(req.Token, out var draft))
                return BadRequest(new { success = false, reply = "Yêu cầu xác nhận đã hết hạn. Bạn vui lòng gọi món lại nhé!", action = "NONE" });

            if (draft.ExpiresAt < DateTime.UtcNow)
            {
                PendingRobotOrders.TryRemove(req.Token, out _);
                return BadRequest(new { success = false, reply = "Yêu cầu xác nhận đã hết hạn. Bạn vui lòng gọi món lại nhé!", action = "NONE" });
            }

            if (draft.MaBan != req.MaBan)
                return BadRequest(new { success = false, reply = "Đơn xác nhận không thuộc bàn hiện tại.", action = "NONE" });

            // Xóa token trước khi ghi đơn để không thể gửi lặp xác nhận.
            if (!PendingRobotOrders.TryRemove(req.Token, out draft))
                return BadRequest(new { success = false, reply = "Đơn này đã được xử lý hoặc đã hết hạn.", action = "NONE" });

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

            if (!sanPhams.Any(s => s.MaSanPham == draft.MaSanPham))
                return BadRequest(new { success = false, reply = "Món này hiện không còn được bán. Bạn chọn món khác nhé!", action = "NONE" });

            var ban = await _context.Bans.FindAsync(draft.MaBan);
            if (ban == null)
                return NotFound(new { success = false, reply = "Không tìm thấy bàn đặt món.", action = "NONE" });

            var args = new JsonObject
            {
                ["ma_san_pham"] = draft.MaSanPham,
                ["so_luong"] = draft.SoLuong,
                ["size"] = draft.Size,
                ["ghi_chu"] = draft.GhiChu
            };

            var result = await ToolThemMonVaoBan(args, draft.MaBan, sanPhams);
            bool added = result.Action == "ORDER_ADDED";
            return StatusCode(added ? 200 : 400, new
            {
                success = added,
                transcript = "",
                reply = BuildVoiceToolReply(result.Action, result.Result),
                action = result.Action,
                suggestedItems = Array.Empty<object>(),
                pendingOrder = (object?)null
            });
        }

        // Hủy bản nháp nếu khách chọn "Không đúng, sửa lại".
        [HttpPost]
        public IActionResult HuyDonChoXacNhan([FromBody] RobotOrderConfirmationRequest req)
        {
            if (req != null && !string.IsNullOrWhiteSpace(req.Token) &&
                PendingRobotOrders.TryGetValue(req.Token, out var draft) && draft.MaBan == req.MaBan)
            {
                PendingRobotOrders.TryRemove(req.Token, out _);
            }

            return Ok(new
            {
                success = true,
                reply = "Dạ, mình chưa thêm món vào đơn. Bạn nói lại món muốn gọi nhé!",
                action = "NONE",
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
                    reply = "Mình chưa nhận được âm thanh. Bạn thử nói lại nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }

            if (audio.Length > 10 * 1024 * 1024)
            {
                return BadRequest(new
                {
                    transcript = "",
                    reply = "Đoạn ghi âm hơi dài. Bạn nói ngắn gọn hơn nhé!",
                    action = "NONE",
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
                    _logger.LogWarning(
                        "Voice upload is not a valid WAV file. Size={AudioSize}, ContentType={ContentType}",
                        audioBytes.Length,
                        audio.ContentType);

                    return Ok(new
                    {
                        transcript = "",
                        reply = "Âm thanh chưa đúng định dạng. Bạn tải lại trang và thử nói lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                _logger.LogInformation(
                    "Voice request received. Table={TableId}, AudioSize={AudioSize}, TranscribeModel={TranscribeModel}, AgentModel={AgentModel}",
                    resolvedMaBan,
                    audioBytes.Length,
                    VoiceTranscriptionModel,
                    model);

                // Bước 1: Nhận dạng tiếng Việt với danh sách tên món lấy từ thực đơn.
                string transcript = await TranscribeVietnameseAudioAsync(audioBytes, sanPhams, apiKey);

                _logger.LogInformation(
                    "Voice transcript received. Table={TableId}, TranscriptLength={TranscriptLength}",
                    resolvedMaBan,
                    transcript.Length);

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    return Ok(new
                    {
                        transcript = "",
                        reply = "Mình chưa nghe rõ lời bạn. Bạn nói gần micro hơn và thử lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                // Bước 2: đưa bản chép lời nguyên văn cho AI Agent xử lý nghiệp vụ.
                return await XuLyAiAgent(
                    ban,
                    resolvedMaBan,
                    sanPhams,
                    apiKey,
                    model,
                    textInput: transcript,
                    isVoiceInput: true);
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogError(ex, "Gemini transcription or agent request timed out.");
                return Ok(new
                {
                    transcript = "",
                    reply = "Nhận diện giọng nói đang mất nhiều thời gian. Bạn thử nói câu ngắn hơn nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Gemini transcription request failed.");
                return Ok(new
                {
                    transcript = "",
                    reply = "Mình chưa kết nối được dịch vụ nhận diện giọng nói. Bạn thử lại sau nhé!",
                    action = "NONE",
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
                    suggestedItems = Array.Empty<object>()
                });
            }
        }

        // Lõi xử lý Gemini Function Calling 4 Tools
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
                    ? @"7. Nội dung người dùng gửi đã được chuyển thành văn bản bởi mô hình nhận diện giọng nói chuyên biệt. Hãy coi chính văn bản người dùng là nguồn sự thật; không tự diễn giải lại thành tên món khác.
8. Nếu văn bản không có tên món rõ ràng, hoặc không khớp chắc chắn với thực đơn, KHÔNG gọi công cụ đặt món. Hãy hỏi khách nói lại tên món ngắn gọn.
9. Chỉ gọi `tim_mon` khi khách thực sự yêu cầu tư vấn hoặc gợi ý món. Nếu khách yêu cầu đặt món, chỉ tạo bản nháp bằng `them_mon_vao_ban`; công cụ này KHÔNG ghi món vào hóa đơn.
10. Tuyệt đối không tự thay món khách yêu cầu bằng món khác. Chỉ chọn sản phẩm có tên xuất hiện rõ trong lời khách; phía máy chủ còn kiểm tra lại trước khi tạo bản nháp.
11. Sau khi tạo bản nháp, phải đọc lại đúng tên món, số lượng, size và ghi chú, yêu cầu khách nhấn nút xác nhận trên giao diện. Không được nói đã thêm vào hóa đơn trước khi khách xác nhận."
                    : "";

                string systemPrompt = $@"Bạn là Robot Barista nhân viên ảo thân thiện, lễ phép của quán cà phê CoffeeHub, đang phục vụ khách tại {ban?.TenBan ?? "Bàn 01"}.
Nhiệm vụ của bạn:
1. Tư vấn thực đơn, giải đáp đồ uống/bánh ngọt dựa ĐÚNG trên danh sách thực đơn đang bán bên dưới. Không bịa ra món ngoài thực đơn.
2. Khi khách hỏi gợi ý món theo nhu cầu (tỉnh táo, ít ngọt, giải nhiệt, bán chạy...), hãy gọi công cụ `tim_mon` với từ khóa phù hợp.
3. Khi khách yêu cầu đặt món cụ thể (ví dụ: 'cho mình 1 bạc xỉu ít đá', 'đặt 2 trà đào size L', 'cho 1 bánh tiramisu'), hãy gọi công cụ `them_mon_vao_ban` để TẠO BẢN NHÁP chờ khách xác nhận. Công cụ này không ghi dữ liệu vào hóa đơn. Đọc lại chính xác món, số lượng, size và ghi chú; khách phải nhấn nút xác nhận thì hệ thống mới lưu vào hóa đơn. Nếu không chắc tên món, hãy hỏi lại. Món thuộc Loai='DoAn/Banh' không có size và không có đường/đá.
4. Khi khách cần gặp phục vụ, xin thêm nước lọc, khăn giấy, đá..., hãy gọi công cụ `goi_nhan_vien`.
5. Khi khách yêu cầu tính tiền hoặc thanh toán, hãy gọi công cụ `yeu_cau_thanh_toan`.
6. Trả lời bằng tiếng Việt tự nhiên, ngắn gọn (2-3 câu), ấm áp, dễ đọc thành giọng nói (không dùng ký tự markdown phức tạp như ** hay #).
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
                                ["description"] = "Tạo bản nháp đặt món để khách kiểm tra và xác nhận. KHÔNG ghi vào hóa đơn; chỉ lưu khi khách bấm nút xác nhận trên giao diện.",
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
                                        ["phuong_thuc"] = new JsonObject { ["type"] = "STRING", ["description"] = "Phương thức khách muốn thanh toán nếu có (tiền mặt, chuyển khoản, quét QR)" }
                                    }
                                }
                            }
                        }
                    }
                };

                var initialParts = new JsonArray();
                initialParts.Add(new JsonObject { ["text"] = textInput });

                var contents = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = initialParts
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

                    var requestTimer = System.Diagnostics.Stopwatch.StartNew();
                    var httpRes = await _httpClient.PostAsync(endpoint, new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
                    string rawJson = await httpRes.Content.ReadAsStringAsync();
                    requestTimer.Stop();

                    _logger.LogInformation(
                        "Gemini agent request completed. Turn={Turn}, DurationMs={DurationMs}, HTTP={StatusCode}, IsVoiceInput={IsVoiceInput}",
                        turn + 1,
                        requestTimer.ElapsedMilliseconds,
                        (int)httpRes.StatusCode,
                        isVoiceInput);

                    if (!httpRes.IsSuccessStatusCode)
                    {
                        _logger.LogWarning(
                            "Gemini Agent request failed. HTTP={StatusCode}. Response={GeminiResponse}",
                            (int)httpRes.StatusCode,
                            rawJson);

                        if (isVoiceInput)
                        {
                            string message = (int)httpRes.StatusCode switch
                            {
                                400 => "Gemini không xử lý được yêu cầu vừa rồi. Bạn thử diễn đạt ngắn gọn hơn nhé!",
                                401 or 403 => "Gemini API Key không hợp lệ hoặc chưa có quyền sử dụng model.",
                                404 => "Không tìm thấy model Gemini. Hãy kiểm tra Gemini:Model trên Render.",
                                429 => "Gemini đang quá tải hoặc vượt giới hạn sử dụng. Bạn thử lại sau nhé!",
                                _ => $"Gemini gặp lỗi khi xử lý yêu cầu (HTTP {(int)httpRes.StatusCode})."
                            };

                            return Ok(new
                            {
                                transcript = "",
                                reply = message,
                                action = "NONE",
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
                            voiceToolReply = "Dạ, mình chưa tìm thấy món khớp chính xác với yêu cầu. Bạn nói rõ tên món hoặc cho mình biết bạn muốn uống nhóm cà phê hay trà nhé!";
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
                    finalReply = "Dạ mình đã xử lý yêu cầu cho bạn rồi ạ! Bạn cần mình hỗ trợ thêm món gì nữa không?";
                }

                finalReply = Regex.Replace(finalReply, @"[*#_`]", "");

                return Ok(new
                {
                    transcript = isVoiceInput ? voiceTranscript : textInput,
                    reply = finalReply,
                    action = clientAction,
                    suggestedItems = suggestedItems,
                    pendingOrder = pendingOrder
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error inside Gemini AI Agent.");

                if (isVoiceInput)
                {
                    string voiceError = ex switch
                    {
                        TaskCanceledException => "Gemini phản hồi quá thời gian. Bạn thử lại sau ít giây nhé!",
                        HttpRequestException => "Không kết nối được với Gemini. Bạn kiểm tra kết nối mạng rồi thử lại nhé!",
                        JsonException => "Gemini trả về dữ liệu chưa đúng định dạng. Bạn thử nói lại nhé!",
                        _ => "Robot gặp lỗi khi xử lý yêu cầu. Bạn thử lại hoặc nhập tin nhắn bên dưới nhé!"
                    };

                    return Ok(new
                    {
                        transcript = "",
                        reply = voiceError,
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
            }
        }

        // =========================================================================
        // 4 CÔNG CỤ (TOOLS) C# CHO AI AGENT THAO TÁC TRỰC TIẾP VỚI DATABASE
        // =========================================================================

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

            foreach (var expired in PendingRobotOrders.Where(x => x.Value.ExpiresAt < DateTime.UtcNow).Select(x => x.Key).ToList())
                PendingRobotOrders.TryRemove(expired, out _);

            string token = Guid.NewGuid().ToString("N");
            PendingRobotOrders[token] = new PendingRobotOrder(
                maBan, maSp, soLuong, size, fullNote, DateTime.UtcNow.AddMinutes(3));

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

        // =========================================================================
        // CÁC HÀM HỖ TRỢ NGHIỆP VỤ CSDL & DỰ PHÒNG
        // =========================================================================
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
                    reply = $"Mình tìm thấy {string.Join(", ", monKhop.Select(m => m.tenSanPham))} phù hợp với bạn. Bạn bấm nút bên dưới để thêm vào giỏ nhé!",
                    action = "SUGGEST_ITEMS",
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
                reply = "Dưới đây là những món được yêu thích nhất tại CoffeeHub hôm nay. Bạn muốn thử món nào ạ?",
                action = "SUGGEST_ITEMS",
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