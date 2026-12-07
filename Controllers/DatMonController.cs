using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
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
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

        public DatMonController(AppDbContext context, IHubContext<CafeHub> hubContext, IConfiguration config)
        {
            _context = context;
            _hubContext = hubContext;
            _config = config;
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
            string model = _config["Gemini:Model"] ?? "gemini-2.5-flash";

            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI"))
            {
                return await XuLyDuPhongKhongCoKey(msg, maBan, sanPhams);
            }

            return await XuLyAiAgent(ban, maBan, sanPhams, apiKey, model, textInput: msg);
        }

        // 3B. API AI AGENT ROBOT BARISTA (Giọng nói WAV 16kHz -> STT -> AI Agent 4 Tools)
        [HttpPost]
        public async Task<IActionResult> TuVanRobotGiongNoi(IFormFile? audio, [FromForm] int maBan)
        {
            if (audio == null || audio.Length == 0)
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Mình chưa thu được âm thanh, bạn chạm vào mình nói lại nhé!",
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

            string apiKey = _config["Gemini:ApiKey"] ?? "";
            string model = _config["Gemini:Model"] ?? "gemini-2.5-flash";

            if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("DÁN_GEMINI"))
            {
                return Ok(new
                {
                    transcript = "",
                    reply = "Hệ thống chưa cấu hình Gemini API Key để nghe giọng nói. Bạn gõ tin nhắn bên dưới giúp mình nhé!",
                    action = "NONE",
                    suggestedItems = Array.Empty<object>()
                });
            }

            try
            {
                using var ms = new MemoryStream();
                await audio.CopyToAsync(ms);
                string base64Audio = Convert.ToBase64String(ms.ToArray());
                string mimeType = string.IsNullOrWhiteSpace(audio.ContentType) ? "audio/wav" : audio.ContentType.Split(';')[0].Trim();

                // BƯỚC 1: Chuyển âm thanh WAV thành văn bản tiếng Việt thuần túy (không kèm tools để tránh lỗi 400)
                string sttEndpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}";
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
                                    ["text"] = "Hãy nghe đoạn âm thanh này và chép lại chính xác những gì người nói bằng tiếng Việt. Chỉ trả về đúng câu nói đó, không giải thích thêm. Nếu không có tiếng người nói thì trả về rỗng."
                                }
                            }
                        }
                    },
                    ["generationConfig"] = new JsonObject { ["temperature"] = 0.1 }
                };

                var sttRes = await _httpClient.PostAsync(sttEndpoint, new StringContent(sttPayload.ToJsonString(), Encoding.UTF8, "application/json"));
                string sttRaw = await sttRes.Content.ReadAsStringAsync();

                if (!sttRes.IsSuccessStatusCode)
                {
                    return Ok(new
                    {
                        reply = $"Lỗi kết nối AI nghe giọng nói ({(int)sttRes.StatusCode}). Bạn thử chạm lại hoặc nhắn tin bên dưới nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                var sttDoc = JsonNode.Parse(sttRaw);
                string transcript = sttDoc?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>()?.Trim() ?? "";

                if (string.IsNullOrWhiteSpace(transcript))
                {
                    return Ok(new
                    {
                        reply = "Mình chưa nghe rõ tiếng của bạn, bạn ghé gần điện thoại hơn và nói lại nhé!",
                        action = "NONE",
                        suggestedItems = Array.Empty<object>()
                    });
                }

                // BƯỚC 2: Đưa câu vừa nghe được vào AI Agent Function Calling xử lý đặt món
                return await XuLyAiAgent(ban, resolvedMaBan, sanPhams, apiKey, model, textInput: transcript);
            }
            catch (Exception ex)
            {
                return Ok(new
                {
                    reply = "Lỗi xử lý âm thanh: " + ex.Message,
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
            string textInput)
        {
            try
            {
                var suggestedItems = new List<object>();
                string clientAction = "NONE";

                string menuContext = string.Join("\n", sanPhams.Select(s =>
                    $"- MaSanPham={s.MaSanPham} | Ten='{s.TenSanPham}' | DanhMuc='{s.DanhMuc?.TenDanhMuc}' | Loai='{(LaMonAn(s) ? "DoAn/Banh" : "DoUong")}' | Gia={s.DonGia:0}đ"));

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
                                        ["tu_khoa"] = new JsonObject { ["type"] = "STRING", ["description"] = "Tên món hoặc nhóm hương vị (ví dụ: cà phê, trà, bạc xỉu, bánh, tất cả)" }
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
                            ["temperature"] = 0.4
                        }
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
                            "them_mon_vao_ban" => await ToolThemMonVaoBan(args, maBan, sanPhams),
                            "goi_nhan_vien" => await ToolGoiNhanVien(args, maBan),
                            "yeu_cau_thanh_toan" => await ToolYeuCauThanhToan(args, maBan),
                            _ => (new { status = "error", message = "Hàm không tồn tại" }, clientAction)
                        };

                        if (!string.IsNullOrEmpty(exec.Action) && exec.Action != "NONE")
                        {
                            clientAction = exec.Action;
                        }

                        functionResponseParts.Add(new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"] = fnName,
                                ["response"] = JsonNode.Parse(JsonSerializer.Serialize(exec.Result))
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
            catch
            {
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

            if (!matched.Any()) matched = sanPhams.Take(3).ToList();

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

    public class YeuCauHoTroRequest
    {
        public int MaBan { get; set; }
        public string LoaiYeuCau { get; set; } = string.Empty;
        public string NoiDung { get; set; } = string.Empty;
    }
}