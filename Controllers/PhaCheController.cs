using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;

namespace CoffeeAgent.Controllers
{
    [Authorize(Roles = "Admin,PhaChe")]
    public class PhaCheController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;

        public PhaCheController(AppDbContext context, IHubContext<CafeHub> hubContext)
        {
            _context = context;
            _hubContext = hubContext;
        }

        public async Task<IActionResult> Index(int? maHoaDonChon)
        {
            // Lấy tất cả hóa đơn đang phục vụ (bao gồm cả món ChoPhaChe, DangPha và DaLenMon để tính % tiến độ)
            var danhSachDon = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons!)
                    .ThenInclude(ct => ct.SanPham)
                .Where(h => h.TrangThai == "DangPhucVu" &&
                            h.ChiTietHoaDons != null &&
                            h.ChiTietHoaDons.Any(ct => ct.TrangThaiMon != "DaLenMon"))
                .OrderBy(h => h.NgayTao)
                .ToListAsync();

            // Thống kê số món đã hoàn thành hôm nay
            int daHoanThanhHomNay = await _context.ChiTietHoaDons
                .Include(ct => ct.HoaDon)
                .CountAsync(ct => ct.TrangThaiMon == "DaLenMon" &&
                                  ct.HoaDon != null &&
                                  ct.HoaDon.NgayTao.Date == DateTime.Today);

            ViewBag.MaHoaDonChon = maHoaDonChon ?? danhSachDon.FirstOrDefault()?.MaHoaDon;
            ViewBag.DaHoanThanhHomNay = daHoanThanhHomNay;

            return View(danhSachDon);
        }

        [HttpPost]
        public async Task<IActionResult> CapNhatMon(int maChiTiet, string trangThaiMoi, int? maHoaDonChon)
        {
            var chiTiet = await _context.ChiTietHoaDons
                .Include(c => c.HoaDon)
                    .ThenInclude(h => h!.Ban)
                .Include(c => c.SanPham)
                .FirstOrDefaultAsync(c => c.MaChiTiet == maChiTiet);

            if (chiTiet != null)
            {
                chiTiet.TrangThaiMon = trangThaiMoi;
                await _context.SaveChangesAsync();

                if (trangThaiMoi == "DaLenMon")
                {
                    string tenBan = chiTiet.HoaDon?.Ban?.TenBan ?? "Bàn khách";
                    string tenMon = chiTiet.SanPham?.TenSanPham ?? "Món";
                    await _hubContext.Clients.All.SendAsync("CapNhatPhaChe", tenBan, $"Đã pha xong: {tenMon}");
                }
            }

            return RedirectToAction(nameof(Index), new { maHoaDonChon });
        }

        [HttpPost]
        public async Task<IActionResult> HoanThanhCaBan(int maHoaDon)
        {
            var hoaDon = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons)
                .FirstOrDefaultAsync(h => h.MaHoaDon == maHoaDon);

            if (hoaDon != null && hoaDon.ChiTietHoaDons != null)
            {
                foreach (var ct in hoaDon.ChiTietHoaDons)
                {
                    ct.TrangThaiMon = "DaLenMon";
                }
                await _context.SaveChangesAsync();

                string tenBan = hoaDon.Ban?.TenBan ?? "Bàn khách";
                await _hubContext.Clients.All.SendAsync("CapNhatPhaChe", tenBan, "Đã hoàn thành toàn bộ đồ uống!");
            }

            return RedirectToAction(nameof(Index));
        }
    }
}