using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;

namespace CoffeeAgent.Controllers
{
    [Authorize(Roles = "Admin,ThuNgan")]
    public class ThuNganController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;

        public ThuNganController(AppDbContext context, IHubContext<CafeHub> hubContext)
        {
            _context = context;
            _hubContext = hubContext;
        }

        public async Task<IActionResult> Index()
        {
            var danhSachBan = await _context.Bans
                .OrderBy(b => b.MaBan)
                .ToListAsync();

            var hoaDonDangPhucVu = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons!)
                    .ThenInclude(ct => ct.SanPham)
                .Where(h => h.TrangThai == "DangPhucVu")
                .OrderByDescending(h => h.NgayTao)
                .ToListAsync();

            var yeuCauHoTro = await _context.YeuCauHoTros
                .Include(y => y.Ban)
                .Where(y => y.TrangThai == "ChoXuLy")
                .OrderByDescending(y => y.ThoiGianTao)
                .ToListAsync();

            var doanhThuHomNay = await _context.HoaDons
                .Where(h => h.TrangThai == "DaThanhToan" && h.NgayTao.Date == DateTime.Today)
                .SumAsync(h => (decimal?)h.TongTien) ?? 0;

            ViewBag.HoaDons = hoaDonDangPhucVu;
            ViewBag.YeuCaus = yeuCauHoTro;
            ViewBag.DoanhThuHomNay = doanhThuHomNay;

            return View(danhSachBan);
        }

        [HttpPost]
        public async Task<IActionResult> ThanhToan(int maHoaDon, string phuongThucThanhToan = "TienMat")
        {
            var hoaDon = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons)
                .FirstOrDefaultAsync(h => h.MaHoaDon == maHoaDon);

            if (hoaDon != null)
            {
                if (hoaDon.ChiTietHoaDons != null && hoaDon.ChiTietHoaDons.Any())
                {
                    hoaDon.TongTien = hoaDon.ChiTietHoaDons.Sum(ct => ct.SoLuong * ct.DonGiaLucDat);
                    foreach (var ct in hoaDon.ChiTietHoaDons)
                    {
                        ct.TrangThaiMon = "DaLenMon";
                    }
                }

                hoaDon.TrangThai = "DaThanhToan";

                if (hoaDon.Ban != null)
                {
                    hoaDon.Ban.TrangThai = "Trong";
                }

                await _context.SaveChangesAsync();

                string tenBan = hoaDon.Ban?.TenBan ?? $"Bàn {hoaDon.MaBan}";
                string tenPhuongThuc = phuongThucThanhToan switch
                {
                    "ChuyenKhoan" => "Chuyển khoản",
                    "MoMo" => "MoMo",
                    _ => "Tiền mặt"
                };

                TempData["ThongBao"] = $"Đã thanh toán thành công #DH{hoaDon.MaHoaDon:D4} ({tenBan}) - {hoaDon.TongTien:N0}đ ({tenPhuongThuc}).";
                await _hubContext.Clients.All.SendAsync("CapNhatPhaChe", tenBan, $"Đã thanh toán ({tenPhuongThuc}) & trả bàn");
            }

            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        public async Task<IActionResult> XuLyYeuCau(int maYeuCau)
        {
            var yeuCau = await _context.YeuCauHoTros.FindAsync(maYeuCau);
            if (yeuCau != null)
            {
                yeuCau.TrangThai = "DaXuLy";
                await _context.SaveChangesAsync();
                TempData["ThongBao"] = "Đã đánh dấu hoàn thành yêu cầu hỗ trợ.";
            }
            return RedirectToAction(nameof(Index));
        }
    }
}