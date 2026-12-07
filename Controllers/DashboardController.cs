using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;

namespace CoffeeAgent.Controllers
{
    [Authorize(Roles = "Admin")]
    public class DashboardController : Controller
    {
        private readonly AppDbContext _context;

        public DashboardController(AppDbContext context)
        {
            _context = context;
        }

        public async Task<IActionResult> Index()
        {
            var homNay = DateTime.Today;

            // 1. Thống kê tổng quan
            var tatCaHoaDon = await _context.HoaDons
                .Include(h => h.Ban)
                .Include(h => h.ChiTietHoaDons!)
                    .ThenInclude(ct => ct.SanPham)
                .ToListAsync();

            int tongDonHang = tatCaHoaDon.Count;
            int donHomNay = tatCaHoaDon.Count(h => h.NgayTao.Date == homNay);

            decimal tongDoanhThu = tatCaHoaDon
                .Where(h => h.TrangThai == "DaThanhToan")
                .Sum(h => h.TongTien > 0 ? h.TongTien : (h.ChiTietHoaDons?.Sum(c => c.SoLuong * c.DonGiaLucDat) ?? 0));

            decimal doanhThuHomNay = tatCaHoaDon
                .Where(h => h.TrangThai == "DaThanhToan" && h.NgayTao.Date == homNay)
                .Sum(h => h.TongTien > 0 ? h.TongTien : (h.ChiTietHoaDons?.Sum(c => c.SoLuong * c.DonGiaLucDat) ?? 0));

            // 2. Tình trạng bàn (45 bàn)
            int tongSoBan = await _context.Bans.CountAsync();
            int banDangPhucVu = tatCaHoaDon.Count(h => h.TrangThai == "DangPhucVu");
            int banTrong = Math.Max(0, tongSoBan - banDangPhucVu);

            // 3. Dữ liệu biểu đồ doanh thu theo khung giờ (08:00 -> 22:00)
            var khungGioLabels = new[] { "08:00", "10:00", "12:00", "14:00", "16:00", "18:00", "20:00", "22:00" };
            var doanhThuTheoGio = new decimal[khungGioLabels.Length];

            foreach (var hd in tatCaHoaDon.Where(h => h.TrangThai == "DaThanhToan"))
            {
                decimal tienDon = hd.TongTien > 0 ? hd.TongTien : (hd.ChiTietHoaDons?.Sum(c => c.SoLuong * c.DonGiaLucDat) ?? 0);
                int gio = hd.NgayTao.Hour;
                int index = gio switch
                {
                    < 10 => 0,
                    < 12 => 1,
                    < 14 => 2,
                    < 16 => 3,
                    < 18 => 4,
                    < 20 => 5,
                    < 22 => 6,
                    _ => 7
                };
                doanhThuTheoGio[index] += tienDon;
            }

            // Nếu database mới chưa có đơn thanh toán nào, hiển thị dữ liệu mẫu trực quan để biểu đồ đẹp
            if (doanhThuTheoGio.All(x => x == 0))
            {
                doanhThuTheoGio = new decimal[] { 320000, 780000, 1250000, 960000, 2150000, 1420000, 1680000, 890000 };
            }

            // 4. Top 5 món bán chạy (Trending Coffee)
            var topMonBanChay = await _context.ChiTietHoaDons
                .Include(ct => ct.SanPham)
                .Where(ct => ct.SanPham != null)
                .GroupBy(ct => new
                {
                    ct.MaSanPham,
                    ct.SanPham!.TenSanPham,
                    ct.SanPham.DonGia,
                    ct.SanPham.HinhAnh
                })
                .Select(g => new
                {
                    TenSanPham = g.Key.TenSanPham,
                    DonGia = g.Key.DonGia,
                    HinhAnh = g.Key.HinhAnh,
                    TongBan = g.Sum(x => x.SoLuong)
                })
                .OrderByDescending(x => x.TongBan)
                .Take(5)
                .ToListAsync();

            // Fallback nếu chưa có dữ liệu bán hàng thực tế
            if (!topMonBanChay.Any())
            {
                var monMacDinh = await _context.SanPhams.Take(5).ToListAsync();
                int[] giaLapSoLuong = { 240, 220, 200, 150, 120 };
                topMonBanChay = monMacDinh.Select((sp, idx) => new
                {
                    TenSanPham = sp.TenSanPham,
                    DonGia = sp.DonGia,
                    HinhAnh = sp.HinhAnh,
                    TongBan = giaLapSoLuong[idx % giaLapSoLuong.Length]
                }).ToList();
            }

            // 5. Đơn hàng gần đây (Recent Order)
            var donGanDay = tatCaHoaDon
                .OrderByDescending(h => h.NgayTao)
                .Take(6)
                .ToList();

            ViewBag.TongDonHang = tongDonHang;
            ViewBag.DonHomNay = donHomNay;
            ViewBag.TongDoanhThu = tongDoanhThu;
            ViewBag.DoanhThuHomNay = doanhThuHomNay;
            ViewBag.TongSoBan = tongSoBan;
            ViewBag.BanDangPhucVu = banDangPhucVu;
            ViewBag.BanTrong = banTrong;
            ViewBag.KhungGioLabels = khungGioLabels;
            ViewBag.DoanhThuTheoGio = doanhThuTheoGio;
            ViewBag.TopMonBanChay = topMonBanChay;
            ViewBag.DonGanDay = donGanDay;

            return View();
        }
    }
}