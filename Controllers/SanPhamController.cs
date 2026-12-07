using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;
using CoffeeAgent.Models;

namespace CoffeeAgent.Controllers
{
    [Authorize(Roles = "Admin")]
    public class SanPhamController : Controller
    {
        private readonly AppDbContext _context;
        private readonly IWebHostEnvironment _env;

        public SanPhamController(AppDbContext context, IWebHostEnvironment env)
        {
            _context = context;
            _env = env;
        }

        public async Task<IActionResult> Index(int? maDanhMuc)
        {
            ViewBag.DanhMucs = await _context.DanhMucs.ToListAsync();
            ViewBag.MaDanhMucChon = maDanhMuc;
            ViewBag.TongTatCa = await _context.SanPhams.CountAsync();
            ViewBag.SoLuongTheoDanhMuc = await _context.SanPhams
                .GroupBy(s => s.MaDanhMuc)
                .ToDictionaryAsync(g => g.Key, g => g.Count());

            var query = _context.SanPhams.Include(s => s.DanhMuc).AsQueryable();
            if (maDanhMuc.HasValue && maDanhMuc.Value > 0)
            {
                query = query.Where(s => s.MaDanhMuc == maDanhMuc.Value);
            }

            var dsMon = await query.OrderByDescending(s => s.MaSanPham).ToListAsync();
            return View(dsMon);
        }

        [HttpPost]
        public async Task<IActionResult> ThemDanhMuc(string tenDanhMuc)
        {
            if (!string.IsNullOrWhiteSpace(tenDanhMuc))
            {
                _context.DanhMucs.Add(new DanhMuc { TenDanhMuc = tenDanhMuc.Trim() });
                await _context.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        public async Task<IActionResult> LuuMon(
            int MaSanPham,
            string TenSanPham,
            int MaDanhMuc,
            decimal DonGia,
            string? MoTa,
            bool DangBan,
            IFormFile? FileAnh,
            string? HinhAnhUrl,
            int? maDanhMucHienTai)
        {
            if (string.IsNullOrWhiteSpace(TenSanPham))
                return RedirectToAction(nameof(Index), new { maDanhMuc = maDanhMucHienTai });

            string? duongDanAnh = HinhAnhUrl;

            // Nếu người dùng tải ảnh từ máy lên
            if (FileAnh != null && FileAnh.Length > 0)
            {
                string folder = Path.Combine(_env.WebRootPath, "images", "menu");
                if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);

                string fileName = $"{Guid.NewGuid()}{Path.GetExtension(FileAnh.FileName)}";
                string filePath = Path.Combine(folder, fileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await FileAnh.CopyToAsync(stream);
                }
                duongDanAnh = $"/images/menu/{fileName}";
            }

            if (MaSanPham == 0)
            {
                // Thêm món mới
                var monMoi = new SanPham
                {
                    TenSanPham = TenSanPham.Trim(),
                    MaDanhMuc = MaDanhMuc,
                    DonGia = DonGia,
                    MoTa = MoTa,
                    DangBan = DangBan,
                    HinhAnh = duongDanAnh
                };
                _context.SanPhams.Add(monMoi);
            }
            else
            {
                // Cập nhật món đã có
                var monCu = await _context.SanPhams.FindAsync(MaSanPham);
                if (monCu != null)
                {
                    monCu.TenSanPham = TenSanPham.Trim();
                    monCu.MaDanhMuc = MaDanhMuc;
                    monCu.DonGia = DonGia;
                    monCu.MoTa = MoTa;
                    monCu.DangBan = DangBan;
                    if (!string.IsNullOrEmpty(duongDanAnh))
                    {
                        monCu.HinhAnh = duongDanAnh;
                    }
                }
            }

            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index), new { maDanhMuc = maDanhMucHienTai });
        }

        [HttpPost]
        public async Task<IActionResult> DoiTrangThai(int id, int? maDanhMucHienTai)
        {
            var sp = await _context.SanPhams.FindAsync(id);
            if (sp != null)
            {
                sp.DangBan = !sp.DangBan;
                await _context.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Index), new { maDanhMuc = maDanhMucHienTai });
        }

        [HttpPost]
        public async Task<IActionResult> XoaMon(int id, int? maDanhMucHienTai)
        {
            var sp = await _context.SanPhams.FindAsync(id);
            if (sp != null)
            {
                _context.SanPhams.Remove(sp);
                await _context.SaveChangesAsync();
            }
            return RedirectToAction(nameof(Index), new { maDanhMuc = maDanhMucHienTai });
        }
    }
}