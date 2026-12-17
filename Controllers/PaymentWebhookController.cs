using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;

namespace CoffeeAgent.Controllers
{
    [ApiController]
    [Route("api/webhook")]
    public class PaymentWebhookController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;

        public PaymentWebhookController(AppDbContext context, IHubContext<CafeHub> hubContext)
        {
            _context = context;
            _hubContext = hubContext;
        }

        // Model dữ liệu SePay gửi về khi có tiền vào tài khoản
        public class SePayWebhookModel
        {
            public string? Content { get; set; }         // Nội dung chuyển khoản (VD: "DH0001")
            public decimal TransferAmount { get; set; }  // Số tiền nhận được
            public string? TransferType { get; set; }    // "in" là tiền vào
        }

        [HttpPost("sepay")]
        public async Task<IActionResult> NhanThongBaoSePay([FromBody] SePayWebhookModel model)
        {
            // Chỉ xử lý giao dịch tiền vào
            if (model.TransferType != "in" || string.IsNullOrEmpty(model.Content))
                return Ok(new { success = true });

            // Tìm mã đơn theo mẫu "DH0001" trong nội dung chuyển khoản
            var match = Regex.Match(model.Content.ToUpper(), @"DH(\d+)");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int maHoaDon))
                return Ok(new { success = true, message = "Không tìm thấy mã đơn" });

            var hoaDon = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons)
                .FirstOrDefaultAsync(h => h.MaHoaDon == maHoaDon && h.TrangThai == "DangPhucVu");

            if (hoaDon == null)
                return Ok(new { success = true, message = "Đơn đã thanh toán hoặc không tồn tại" });

            decimal tongTien = hoaDon.ChiTietHoaDons?.Sum(ct => ct.SoLuong * ct.DonGiaLucDat) ?? hoaDon.TongTien;

            // Kiểm tra khách chuyển đủ tiền
            if (model.TransferAmount >= tongTien)
            {
                hoaDon.TongTien = tongTien;
                hoaDon.TrangThai = "DaThanhToan";
                if (hoaDon.ChiTietHoaDons != null)
                {
                    foreach (var ct in hoaDon.ChiTietHoaDons)
                        ct.TrangThaiMon = "DaLenMon";
                }
                if (hoaDon.Ban != null)
                    hoaDon.Ban.TrangThai = "Trong";

                await _context.SaveChangesAsync();

                // Bắn SignalR xuống màn hình Thu ngân để tự đóng QR + in hóa đơn
                await _hubContext.Clients.All.SendAsync("DaNhanTienChuyenKhoan", hoaDon.MaHoaDon, hoaDon.Ban?.TenBan ?? $"Bàn {hoaDon.MaBan}", tongTien);
            }

            return Ok(new { success = true });
        }
    }
}