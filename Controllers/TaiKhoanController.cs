using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;

namespace CoffeeAgent.Controllers
{
    public class TaiKhoanController : Controller
    {
        private readonly AppDbContext _context;

        public TaiKhoanController(AppDbContext context)
        {
            _context = context;
        }

        [HttpGet]
        public IActionResult DangNhap(string? returnUrl = null)
        {
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        [HttpPost]
        public async Task<IActionResult> DangNhap(string tenDangNhap, string matKhau, string? returnUrl = null)
        {
            var tk = await _context.TaiKhoans
                .FirstOrDefaultAsync(u => u.TenDangNhap == tenDangNhap && u.MatKhau == matKhau);

            if (tk == null)
            {
                ViewBag.Loi = "Tên đăng nhập hoặc mật khẩu không chính xác!";
                return View();
            }

            // Tạo danh sách quyền (Claims)
            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, tk.TenDangNhap),
                new Claim("HoTen", tk.HoTen),
                new Claim(ClaimTypes.Role, tk.VaiTro)
            };

            var identity = new ClaimsIdentity(claims, "CookieAuth");
            var principal = new ClaimsPrincipal(identity);

            await HttpContext.SignInAsync("CookieAuth", principal);

            if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
                return Redirect(returnUrl);

            // Tự động điều hướng đúng màn hình làm việc theo vai trò
            return tk.VaiTro switch
            {
                "Admin" => RedirectToAction("Index", "Dashboard"),
                "ThuNgan" => RedirectToAction("Index", "ThuNgan"),
                "PhaChe" => RedirectToAction("Index", "PhaChe"),
                _ => RedirectToAction("Index", "Home")
            };
        }

        public async Task<IActionResult> DangXuat()
        {
            await HttpContext.SignOutAsync("CookieAuth");
            return RedirectToAction("DangNhap");
        }

        public IActionResult TuChoiTruyCap()
        {
            return Content("Bạn không có quyền truy cập chức năng này! Vui lòng đăng nhập đúng vai trò.");
        }
    }
}