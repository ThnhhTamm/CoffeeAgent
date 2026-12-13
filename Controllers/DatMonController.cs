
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
        private static readonly HttpClient _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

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

        // 1. Mở trang đặt món từ QR
        public async Task<IActionResult> Index(int? maBan, string? token)
        {
            Ban? ban = null;

            if (maBan.HasValue)
            {
                ban = await _context.Bans.FindAsync(maBan.Value);
            }

            if (ban == null)
            {
                ban = await _context.Bans
                    .OrderBy(b => b.MaBan)
                    .FirstOrDefaultAsync();
            }

            if (ban == null)
            {
                return Content("Chưa có dữ liệu bàn trong hệ thống. Vui lòng tạo bàn ở trang Admin.");
            }

            bool hopLeToken =
                string.IsNullOrEmpty(token) ||
                string.IsNullOrEmpty(ban.MaQR) ||
                ban.MaQR == token ||
                ban.MaBan.ToString() == token;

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
                .FirstOrDefaultAsync(h =>
                    h.MaBan == ban.MaBan &&
                    h.TrangThai == "DangPhucVu");

            ViewBag.Ban = ban;
            ViewBag.DanhMucs = danhMucs;
            ViewBag.HoaDonHienTai = hoaDonHienTai;

            return View(sanPhams);
        }

        // 2. API xác nhận đặt món từ giỏ hàng
        [HttpPost]
        public async Task<IActionResult> XacNhanDatMon([FromBody] DatMonRequest req)
        {
            if (req == null || req.Items == null || !req.Items.Any())
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Giỏ hàng đang trống!"
                });
            }

            var ban = await _context.Bans.FindAsync(req.MaBan);

            if (ban == null)
            {
                return NotFound(new
                {
                    success = false,
                    message = "Không tìm thấy thông tin bàn!"
                });
            }

            var hoaDon = await LayHoacTaoHoaDonBan(ban);

            decimal tongCongThem = 0;

            foreach (var item in req.Items)
            {
                var sp = await _context.SanPhams.FindAsync(item.MaSanPham);

                if (sp == null || !sp.DangBan)
                    continue;

                decimal donGiaThucTe = item.DonGia > 0
                    ? item.DonGia
                    : sp.DonGia;

                tongCongThem += donGiaThucTe * item.SoLuong;

                await ThemHoacCongDonChiTietHoaDon(
                    hoaDon.MaHoaDon,
                    sp.MaSanPham,
                    item.SoLuong,
                    donGiaThucTe,
                    item.GhiChu);
            }

            hoaDon.TongTien += tongCongThem;

            if (ban.TrangThai == "Trong")
            {
                ban.TrangThai = "DangSuDung";
            }

            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync(
                "NhanDonMoi",
                ban.TenBan,
                $"Bàn {ban.TenBan} vừa đặt {req.Items.Sum(x => x.SoLuong)} món mới!");

            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return Ok(new
            {
                success = true,
                maHoaDon = hoaDon.MaHoaDon,
                tongTien = hoaDon.TongTien
            });
        }

        // 3. API AI Agent nhận tin nhắn văn bản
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
                      ?? await _context.Bans
                          .OrderBy(b => b.MaBan)
                          .FirstOrDefaultAsync();

            int maBan = ban?.MaBan ?? 1;

            var sanPhams = await _context.SanPhams
                .Include(s => s.DanhMuc)
                .Where(s => s.DangBan)
                .ToListAsync();

            string apiKey = (_config["Gemini:ApiKey"] ?? "").Trim();
            string model = GetGeminiModel();

            if (string.IsNullOrWhiteSpace(apiKey) ||
                apiKey.Contains("DÁN_GEMINI", StringComparison.OrdinalIgnoreCase))
            {
                return await XuLyDuPhongKhongCoKey(msg, maBan, sanPhams);
            }

            return await XuLyAiAgent(
                ban,
                maBan,
                sanPhams,
                apiKey,
                model,
                textInput: msg);
        }

        // 3B. API nhận diện giọng nói WAV -> Gemini STT -> AI Agent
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
                    reply = "Mình chưa nhận được âm thanh. Bạn chạm vào robot và nói lại nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }

            if (audio.Length > 10 * 1024 * 1024)
            {
                return BadRequest(new
                {
                    transcript = "",
                    reply = "Đoạn ghi âm hơi dài. Bạn nói ngắn gọn hơn và thử lại nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }

            var ban = await _context.Bans.FindAsync(maBan)
                      ?? await _context.Bans
                          .OrderBy(b => b.MaBan)
                          .FirstOrDefaultAsync();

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
                    reply = "Hệ thống chưa được cấu hình Gemini API Key. Bạn có thể nhập tin nhắn bên dưới nhé!",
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
                        reply = "Âm thanh gửi lên không đúng định dạng WAV. Bạn tải lại trang và thử nói lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                _logger.LogInformation(
                    "Received voice audio. Table={TableId}, Size={AudioSize}, ContentType={ContentType}, Model={Model}",
                    resolvedMaBan,
                    audioBytes.Length,
                    audio.ContentType,
                    model);

                string base64Audio = Convert.ToBase64String(audioBytes);
                const string mimeType = "audio/wav";

                // Bước 1: Gemini chuyển âm thanh thành văn bản tiếng Việt
                string sttEndpoint =
                    $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

                var sttPayload = new JsonObject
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
                                        ["mime_type"] = mimeType,
                                        ["data"] = base64Audio
                                    }
                                },
                                new JsonObject
                                {
                                    ["text"] =
                                        "Hãy nghe kỹ đoạn âm thanh và chép lại nguyên văn lời nói bằng tiếng Việt. " +
                                        "Không dịch, không tự thêm nội dung, không trả lời yêu cầu của người nói. " +
                                        "Chỉ trả về câu nói đã nhận diện. Nếu không nghe thấy lời nói rõ ràng, " +
                                        "hãy trả về chuỗi rỗng."
                                }
                            }
                        }
                    },
                    ["generationConfig"] = new JsonObject
                    {
                        ["temperature"] = 0.0
                    }
                };

                using var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    sttEndpoint)
                {
                    Content = new StringContent(
                        sttPayload.ToJsonString(),
                        Encoding.UTF8,
                        "application/json")
                };

                using var sttRes = await _httpClient.SendAsync(request);
                string sttRaw = await sttRes.Content.ReadAsStringAsync();

                if (!sttRes.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "Gemini speech-to-text request failed. HTTP={StatusCode}. Response={GeminiResponse}",
                        (int)sttRes.StatusCode,
                        sttRaw);

                    string errorMessage = (int)sttRes.StatusCode switch
                    {
                        400 => "Gemini không đọc được định dạng hoặc nội dung âm thanh. Hãy thử ghi âm lại.",
                        401 or 403 => "Gemini API Key không hợp lệ hoặc chưa có quyền sử dụng model.",
                        404 => "Không tìm thấy Gemini model đang cấu hình. Hãy kiểm tra Gemini:Model.",
                        429 => "Gemini đang vượt giới hạn lượt gọi. Bạn vui lòng thử lại sau.",
                        _ => $"Gemini đang gặp lỗi khi nhận diện giọng nói (HTTP {(int)sttRes.StatusCode})."
                    };

                    return Ok(new
                    {
                        transcript = "",
                        reply = errorMessage,
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                JsonNode? sttDoc;

                try
                {
                    sttDoc = JsonNode.Parse(sttRaw);
                }
                catch (JsonException jsonEx)
                {
                    _logger.LogError(
                        jsonEx,
                        "Gemini returned invalid JSON for speech-to-text.");

                    return Ok(new
                    {
                        transcript = "",
                        reply = "Phản hồi nhận diện giọng nói không hợp lệ. Bạn thử nói lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                var textParts = sttDoc?["candidates"]?[0]?["content"]?["parts"] as JsonArray;

                string transcript = textParts == null
                    ? ""
                    : string.Join(" ",
                        textParts
                            .Select(part => part?["text"]?.GetValue<string>())
                            .Where(text => !string.IsNullOrWhiteSpace(text)))
                        .Trim();

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    string? blockReason =
                        sttDoc?["promptFeedback"]?["blockReason"]?.GetValue<string>();

                    _logger.LogWarning(
                        "Gemini returned no transcript. BlockReason={BlockReason}. Response={GeminiResponse}",
                        blockReason,
                        sttRaw);

                    return Ok(new
                    {
                        transcript = "",
                        reply = "Mình chưa nhận diện được lời nói. Bạn nói gần micro hơn, giảm tiếng ồn và thử lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                _logger.LogInformation(
                    "Gemini recognized speech successfully. TranscriptLength={TranscriptLength}",
                    transcript.Length);

                // Bước 2: Đưa nội dung nhận diện vào AI Agent
                return await XuLyAiAgent(
                    ban,
                    resolvedMaBan,
                    sanPhams,
                    apiKey,
                    model,
                    textInput: transcript);
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogError(ex, "Gemini speech-to-text request timed out.");

                return Ok(new
                {
                    transcript = "",
                    reply = "Kết nối nhận diện giọng nói bị quá thời gian. Bạn thử lại nhé!",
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
                    reply = "Có lỗi khi xử lý âm thanh. Bạn thử tải lại trang hoặc nhập tin nhắn giúp mình nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }
        }

        // Lõi xử lý Gemini Function Calling
        private async Task<IActionResult> XuLyAiAgent(
            Ban? ban,
            int maBan,
            List<SanPham> sanPhams,
            string apiKey,
            string model,
            string textInput)
        {
            try
            {
                var suggestedItems = new List<object>();
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | " +
                    $"DanhMuc='{s.DanhMuc?.TenDanhMuc}' | " +
                    $"Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | Gia={s.DonGia:0}đ"));

                string systemPrompt = $@"Bạn là Robot Barista nhân viên ảo thân thiện, lễ phép của quán cà phê CoffeeHub, đang phục vụ khách tại {ban?.TenBan ?? "Bàn 01"}.
Nhiệm vụ của bạn:
1. Tư vấn thực đơn, giải đáp đồ uống/bánh ngọt dựa ĐÚNG trên danh sách thực đơn đang bán bên dưới. Không bịa ra món ngoài thực đơn.
2. Khi khách hỏi gợi ý món theo nhu cầu (tỉnh táo, ít ngọt, giải nhiệt, bán chạy...), hãy gọi công cụ `tim_mon` với từ khóa phù hợp.
3. Khi khách chốt gọi/đặt món cụ thể (ví dụ: 'cho mình 1 bạc xỉu ít đá', 'đặt 2 trà đào size L', 'cho 1 bánh tiramisu'), hãy gọi công cụ `them_mon_vao_ban` để thêm trực tiếp vào hóa đơn của bàn, sau đó xác nhận lại rõ ràng tên món, số lượng và ghi chú với khách (lưu ý: món thuộc Loai='DoAn/Banh' không có size và không có đường/đá).
4. Khi khách cần gặp phục vụ, xin thêm nước lọc, khăn giấy, đá..., hãy gọi công cụ `goi_nhan_vien`.
5. Khi khách yêu cầu tính tiền hoặc thanh toán, hãy gọi công cụ `yeu_cau_thanh_toan`.
6. Trả lời bằng tiếng Việt tự nhiên, ngắn gọn (2-3 câu), ấm áp, dễ đọc thành giọng nói (không dùng ký tự markdown phức tạp như ** hay #).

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
                                        ["tu_khoa"] = new JsonObject
                                        {
                                            ["type"] = "STRING",
                                            ["description"] = "Tên món hoặc nhóm hương vị"
                                        }
                                    },
                                    ["required"] = new JsonArray { "tu_khoa" }
                                }
                            },
                            new JsonObject
                            {
                                ["name"] = "them_mon_vao_ban",
                                ["description"] = "Thêm trực tiếp một món khách đã chọn vào hóa đơn của bàn và gửi xuống quầy pha chế.",
                                ["parameters"] = new JsonObject
                                {
                                    ["type"] = "OBJECT",
                                    ["properties"] = new JsonObject
                                    {
                                        ["ma_san_pham"] = new JsonObject
                                        {
                                            ["type"] = "INTEGER",
                                            ["description"] = "Mã sản phẩm trong thực đơn"
                                        },
                                        ["so_luong"] = new JsonObject
                                        {
                                            ["type"] = "INTEGER",
                                            ["description"] = "Số lượng khách đặt"
                                        },
                                        ["size"] = new JsonObject
                                        {
                                            ["type"] = "STRING",
                                            ["description"] = "Kích cỡ ly S, M hoặc L"
                                        },
                                        ["ghi_chu"] = new JsonObject
                                        {
                                            ["type"] = "STRING",
                                            ["description"] = "Tùy chọn đường, đá, topping hoặc ghi chú"
                                        }
                                    },
                                    ["required"] = new JsonArray
                                    {
                                        "ma_san_pham",
                                        "so_luong"
                                    }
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
                                        ["noi_dung"] = new JsonObject
                                        {
                                            ["type"] = "STRING",
                                            ["description"] = "Nội dung chi tiết khách cần hỗ trợ"
                                        }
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
                                        ["phuong_thuc"] = new JsonObject
                                        {
                                            ["type"] = "STRING",
                                            ["description"] = "Tiền mặt, chuyển khoản hoặc quét QR"
                                        }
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
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = textInput }
                        }
                    }
                };

                string endpoint =
                    $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";

                string finalReply = "";

                for (int turn = 0; turn < 3; turn++)
                {
                    var payload = new JsonObject
                    {
                        ["systemInstruction"] = new JsonObject
                        {
                            ["parts"] = new JsonArray
                            {
                                new JsonObject { ["text"] = systemPrompt }
                            }
                        },
                        ["contents"] = JsonNode.Parse(contents.ToJsonString()),
                        ["tools"] = JsonNode.Parse(toolsDeclaration.ToJsonString()),
                        ["generationConfig"] = new JsonObject
                        {
                            ["temperature"] = 0.4
                        }
                    };

                    var httpRes = await _httpClient.PostAsync(
                        endpoint,
                        new StringContent(
                            payload.ToJsonString(),
                            Encoding.UTF8,
                            "application/json"));

                    string rawJson = await httpRes.Content.ReadAsStringAsync();

                    if (!httpRes.IsSuccessStatusCode)
                    {
                        _logger.LogWarning(
                            "Gemini Agent request failed. HTTP={StatusCode}. Response={Response}",
                            (int)httpRes.StatusCode,
                            rawJson);

                        return await XuLyDuPhongKhongCoKey(
                            textInput,
                            maBan,
                            sanPhams);
                    }

                    var doc = JsonNode.Parse(rawJson);
                    var candidateContent = doc?["candidates"]?[0]?["content"];
                    var parts = candidateContent?["parts"]?.AsArray();

                    if (parts == null || parts.Count == 0)
                        break;

                    contents.Add(JsonNode.Parse(candidateContent!.ToJsonString()));

                    var functionCalls = parts
                        .Where(p => p?["functionCall"] != null)
                        .ToList();

                    if (!functionCalls.Any())
                    {
                        finalReply = string.Join(
                            " ",
                            parts.Select(p => p?["text"]?.GetValue<string>() ?? "")
                        ).Trim();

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
                            "tim_mon" =>
                                ToolTimMon(args, sanPhams, suggestedItems),

                            "them_mon_vao_ban" =>
                                await ToolThemMonVaoBan(args, maBan, sanPhams),

                            "goi_nhan_vien" =>
                                await ToolGoiNhanVien(args, maBan),

                            "yeu_cau_thanh_toan" =>
                                await ToolYeuCauThanhToan(args, maBan),

                            _ => (
                                new { status = "error", message = "Hàm không tồn tại" },
                                "NONE")
                        };

                        if (!string.IsNullOrEmpty(exec.Action) &&
                            exec.Action != "NONE")
                        {
                            clientAction = exec.Action;
                        }

                        functionResponseParts.Add(new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"] = fnName,
                                ["response"] = JsonNode.Parse(
                                    JsonSerializer.Serialize(exec.Result))
                            }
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
                    transcript = textInput,
                    reply = finalReply,
                    action = clientAction,
                    suggestedItems = suggestedItems
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while processing Gemini AI Agent.");
                return await XuLyDuPhongKhongCoKey(textInput, maBan, sanPhams);
            }
        }

        // 4. Các công cụ Tools
        private (object Result, string Action) ToolTimMon(
            JsonObject args,
            List<SanPham> sanPhams,
            List<object> suggestedItems)
        {
            string kw = (args["tu_khoa"]?.GetValue<string>() ?? "")
                .ToLower()
                .Trim();

            var matched = sanPhams
                .Where(s =>
                    string.IsNullOrEmpty(kw) ||
                    kw == "tất cả" ||
                    kw == "best seller" ||
                    s.TenSanPham.ToLower().Contains(kw) ||
                    (s.DanhMuc?.TenDanhMuc?.ToLower().Contains(kw) ?? false))
                .Take(3)
                .ToList();

            if (!matched.Any())
            {
                matched = sanPhams.Take(3).ToList();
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
                items = matched.Select(s => new
                {
                    s.MaSanPham,
                    s.TenSanPham,
                    Gia = s.DonGia
                })
            };

            return (result, "SUGGEST_ITEMS");
        }

        private async Task<(object Result, string Action)> ToolThemMonVaoBan(
            JsonObject args,
            int maBan,
            List<SanPham> sanPhams)
        {
            int maSp = args["ma_san_pham"]?.GetValue<int>() ?? 0;
            int soLuong = Math.Max(
                1,
                args["so_luong"]?.GetValue<int>() ?? 1);

            var sp = sanPhams.FirstOrDefault(s => s.MaSanPham == maSp);

            if (sp == null)
            {
                return (
                    new
                    {
                        success = false,
                        message = "Không tìm thấy sản phẩm trong thực đơn đang bán."
                    },
                    "NONE");
            }

            var ban = await _context.Bans.FindAsync(maBan);

            if (ban == null)
            {
                return (
                    new { success = false, message = "Không tìm thấy bàn." },
                    "NONE");
            }

            bool isFood = LaMonAn(sp);

            string size = isFood
                ? ""
                : (args["size"]?.GetValue<string>() ?? "M").ToUpper();

            string rawNote = args["ghi_chu"]?.GetValue<string>() ?? "";

            decimal phuThuSize = (!isFood && size == "L") ? 10000 : 0;
            decimal donGia = sp.DonGia + phuThuSize;

            string fullNote = isFood
                ? (string.IsNullOrWhiteSpace(rawNote) ? "Phục vụ ngay" : rawNote)
                : $"Size {size}, {(string.IsNullOrWhiteSpace(rawNote) ? "Đường thường, Đá thường" : rawNote)}";

            var hoaDon = await LayHoacTaoHoaDonBan(ban);

            await ThemHoacCongDonChiTietHoaDon(
                hoaDon.MaHoaDon,
                sp.MaSanPham,
                soLuong,
                donGia,
                fullNote);

            hoaDon.TongTien += donGia * soLuong;

            if (ban.TrangThai == "Trong")
            {
                ban.TrangThai = "DangSuDung";
            }

            await _context.SaveChangesAsync();

            string sizeTag = string.IsNullOrEmpty(size) ? "" : $" ({size})";

            await _hubContext.Clients.All.SendAsync(
                "NhanDonMoi",
                ban.TenBan,
                $"[Robot AI] Bàn {ban.TenBan} vừa đặt {soLuong} {sp.TenSanPham}{sizeTag}!");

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

        private async Task<(object Result, string Action)> ToolGoiNhanVien(
            JsonObject args,
            int maBan)
        {
            string noiDung = args["noi_dung"]?.GetValue<string>()
                ?? "Khách yêu cầu hỗ trợ tại bàn";

            var ban = await _context.Bans.FindAsync(maBan);

            if (ban == null)
            {
                return (new { success = false }, "NONE");
            }

            _context.YeuCauHoTros.Add(new YeuCauHoTro
            {
                MaBan = ban.MaBan,
                LoaiYeuCau = "GoiNhanVien",
                NoiDung = $"[Robot AI] {ban.TenBan}: {noiDung}",
                ThoiGianTao = DateTime.Now,
                TrangThai = "ChoXuLy"
            });

            await _context.SaveChangesAsync();

            await _hubContext.Clients.All.SendAsync(
                "NhanYeuCauHoTro",
                ban.TenBan,
                "GoiNhanVien",
                noiDung);

            return (
                new
                {
                    success = true,
                    ban = ban.TenBan,
                    noiDung
                },
                "STAFF_CALLED");
        }

        private async Task<(object Result, string Action)> ToolYeuCauThanhToan(
            JsonObject args,
            int maBan)
        {
            string phuongThuc = args["phuong_thuc"]?.GetValue<string>()
                ?? "Tại bàn";

            var ban = await _context.Bans.FindAsync(maBan);

            if (ban == null)
            {
                return (new { success = false }, "NONE");
            }

            var hoaDon = await _context.HoaDons
                .FirstOrDefaultAsync(h =>
                    h.MaBan == maBan &&
                    h.TrangThai == "DangPhucVu");

            string noiDung =
                $"[Robot AI] {ban.TenBan} yêu cầu thanh toán ({phuongThuc}) - Tổng: {(hoaDon?.TongTien ?? 0):N0}đ";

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

            await _hubContext.Clients.All.SendAsync(
                "NhanYeuCauHoTro",
                ban.TenBan,
                "ThanhToan",
                noiDung);

            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return (
                new
                {
                    success = true,
                    tongTien = hoaDon?.TongTien ?? 0
                },
                "OPEN_PAYMENT");
        }

        // 5. Các hàm hỗ trợ
        private static bool LaMonAn(SanPham sp)
        {
            string check = $"{sp.TenSanPham} {sp.DanhMuc?.TenDanhMuc}".ToLower();

            return check.Contains("bánh") ||
                   check.Contains("đồ ăn") ||
                   check.Contains("snack") ||
                   check.Contains("croissant") ||
                   check.Contains("tiramisu") ||
                   check.Contains("cheesecake");
        }

        private async Task<HoaDon> LayHoacTaoHoaDonBan(Ban ban)
        {
            var hoaDon = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons)
                .FirstOrDefaultAsync(h =>
                    h.MaBan == ban.MaBan &&
                    h.TrangThai == "DangPhucVu");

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

        private async Task ThemHoacCongDonChiTietHoaDon(
            int maHoaDon,
            int maSanPham,
            int soLuong,
            decimal donGia,
            string? ghiChu)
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
            {
                return "https://images.unsplash.com/photo-1509042239860-f550ce710b93?w=300";
            }

            string clean = rawPath.Trim().Replace("\\", "/");

            if (clean.StartsWith("http://") || clean.StartsWith("https://"))
                return clean;

            if (clean.StartsWith("wwwroot/"))
                clean = clean.Substring("wwwroot".Length);

            if (!clean.StartsWith("/"))
            {
                clean = clean.Contains("/")
                    ? "/" + clean
                    : "/images/sanpham/" + clean;
            }

            return clean;
        }

        private async Task<IActionResult> XuLyDuPhongKhongCoKey(
            string msg,
            int maBan,
            List<SanPham> sanPhams)
        {
            string msgLower = msg.ToLower();

            if (msgLower.Contains("thanh toán") ||
                msgLower.Contains("tính tiền"))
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

            if (msgLower.Contains("gọi nhân viên") ||
                msgLower.Contains("hỗ trợ") ||
                msgLower.Contains("thêm nước") ||
                msgLower.Contains("khăn"))
            {
                await ToolGoiNhanVien(
                    new JsonObject { ["noi_dung"] = msg },
                    maBan);

                return Ok(new
                {
                    transcript = msg,
                    reply = "Dạ mình đã báo nhân viên phục vụ ra hỗ trợ bàn mình ngay rồi ạ!",
                    action = "STAFF_CALLED",
                    suggestedItems = Array.Empty<object>()
                });
            }

            var monKhop = sanPhams
                .Where(sp =>
                    msgLower.Contains(sp.TenSanPham.ToLower()) ||
                    sp.TenSanPham
                        .ToLower()
                        .Split(' ')
                        .Any(w => w.Length > 3 && msgLower.Contains(w)))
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

        // 6. API gọi nhân viên / thêm đồ / yêu cầu thanh toán từ giao diện
        [HttpPost]
        public async Task<IActionResult> GuiYeuCauHoTro(
            [FromBody] YeuCauHoTroRequest req)
        {
            var ban = await _context.Bans.FindAsync(req.MaBan);

            if (ban == null)
                return NotFound();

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

            await _hubContext.Clients.All.SendAsync(
                "NhanYeuCauHoTro",
                ban.TenBan,
                req.LoaiYeuCau,
                req.NoiDung);

            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");

            return Ok(new { success = true });
        }

        // 7. API lấy trạng thái đơn hàng hiện tại của bàn
        [HttpGet]
        public async Task<IActionResult> LayTrangThaiDon(int maBan)
        {
            var hoaDon = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .FirstOrDefaultAsync(h =>
                    h.MaBan == maBan &&
                    h.TrangThai == "DangPhucVu");

            if (hoaDon == null)
            {
                return Ok(new
                {
                    hasOrder = false,
                    tongTien = 0,
                    items = Array.Empty<object>()
                });
            }

            var items = (hoaDon.ChiTietHoaDons ?? new List<ChiTietHoaDon>())
                .Select(c => new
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

    public class YeuCauHoTroRequest
    {
        public int MaBan { get; set; }
        public string LoaiYeuCau { get; set; } = string.Empty;
        public string NoiDung { get; set; } = string.Empty;
    }
}
