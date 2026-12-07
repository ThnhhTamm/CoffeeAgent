using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;
using CoffeeAgent.Models;

namespace CoffeeAgent.Controllers
{
    [Authorize(Roles = "Admin")]
    public class BanController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IHubContext<CafeHub> _hubContext;

        public BanController(AppDbContext context, IHubContext<CafeHub> hubContext)
        {
            _context = context;
            _hubContext = hubContext;
        }

        // Hàm chuẩn hóa khu vực từ dữ liệu cũ (VD: "Sân vườn - Bàn 31" -> "Sân vườn")
        private static string LayKhuVucChuan(Ban b)
        {
            if (b.TenBan.Contains(" - "))
            {
                return b.TenBan.Split(" - ")[0].Trim();
            }
            return string.IsNullOrWhiteSpace(b.KhuVuc) ? "Tầng 1" : b.KhuVuc.Trim();
        }

        // Hàm tách số thứ tự bàn để sắp xếp Bàn 01, 02... 10 chuẩn xác
        private static int LaySoThuTuBan(string tenBan)
        {
            var match = Regex.Match(tenBan, @"\d+");
            return match.Success ? int.Parse(match.Value) : 9999;
        }

        public async Task<IActionResult> Index(string? khuVuc)
        {
            var tatCaBan = await _context.Bans.ToListAsync();

            // Tự động đồng bộ lại cột KhuVuc trong DB nếu dữ liệu cũ đang lưu dạng "Tầng 2 - Bàn 16"
            bool coThayDoi = false;
            foreach (var b in tatCaBan)
            {
                string kvChuan = LayKhuVucChuan(b);
                if (b.KhuVuc != kvChuan)
                {
                    b.KhuVuc = kvChuan;
                    coThayDoi = true;
                }
            }
            if (coThayDoi)
            {
                await _context.SaveChangesAsync();
            }

            var hoaDonHienTai = await _context.HoaDons
                .Include(h => h.ChiTietHoaDons!)
                .ThenInclude(c => c.SanPham)
                .Where(h => h.TrangThai == "DangPhucVu")
                .ToListAsync();

            var dsKhuVuc = tatCaBan
                .Select(b => b.KhuVuc)
                .Distinct()
                .OrderBy(k => k)
                .ToList();

            // Mặc định chọn tầng đầu tiên (Tầng 1) để sơ đồ gọn đẹp, không bị dồn 45 bàn
            string khuVucHienTai = string.IsNullOrEmpty(khuVuc)
                ? (dsKhuVuc.FirstOrDefault() ?? "Tầng 1")
                : khuVuc;

            var dsHienThi = khuVucHienTai == "all"
                ? tatCaBan.OrderBy(b => b.KhuVuc).ThenBy(b => LaySoThuTuBan(b.TenBan)).ToList()
                : tatCaBan.Where(b => b.KhuVuc == khuVucHienTai)
                          .OrderBy(b => LaySoThuTuBan(b.TenBan))
                          .ToList();

            ViewBag.TatCaBan = tatCaBan;
            ViewBag.HoaDonHienTai = hoaDonHienTai;
            ViewBag.DanhSachKhuVuc = dsKhuVuc;
            ViewBag.KhuVucChon = khuVucHienTai;

            return View(dsHienThi);
        }

        [HttpPost]
        public async Task<IActionResult> LuuBan(int MaBan, string TenBan, string KhuVuc, string TrangThai)
        {
            if (string.IsNullOrWhiteSpace(TenBan))
                return RedirectToAction(nameof(Index), new { khuVuc = KhuVuc });

            string kv = string.IsNullOrWhiteSpace(KhuVuc) ? "Tầng 1" : KhuVuc.Trim();

            if (MaBan == 0)
            {
                _context.Bans.Add(new Ban
                {
                    TenBan = TenBan.Trim(),
                    KhuVuc = kv,
                    TrangThai = string.IsNullOrWhiteSpace(TrangThai) ? "Trong" : TrangThai,
                    MaQR = Guid.NewGuid().ToString("N")[..8]
                });
            }
            else
            {
                var ban = await _context.Bans.FindAsync(MaBan);
                if (ban != null)
                {
                    ban.TenBan = TenBan.Trim();
                    ban.KhuVuc = kv;
                    ban.TrangThai = TrangThai;
                }
            }

            await _context.SaveChangesAsync();
            await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
            return RedirectToAction(nameof(Index), new { khuVuc = kv });
        }

        [HttpPost]
        public async Task<IActionResult> TaoMoiQR(int id, string? khuVucHienTai)
        {
            var ban = await _context.Bans.FindAsync(id);
            if (ban != null)
            {
                ban.MaQR = Guid.NewGuid().ToString("N")[..8];
                await _context.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Index), new { khuVuc = khuVucHienTai });
        }

        [HttpPost]
        public async Task<IActionResult> XoaBan(int id, string? khuVucHienTai)
        {
            var ban = await _context.Bans.FindAsync(id);
            if (ban != null)
            {
                _context.Bans.Remove(ban);
                await _context.SaveChangesAsync();
                await _hubContext.Clients.All.SendAsync("CapNhatTrangThaiBan");
            }
            return RedirectToAction(nameof(Index), new { khuVuc = khuVucHienTai });
        }
    }
}