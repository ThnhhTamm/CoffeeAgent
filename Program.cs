using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();
builder.Services.AddSignalR();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// Cấu hình Cookie Authentication cho Admin, Thu ngân, Pha chế
builder.Services.AddAuthentication("CookieAuth")
    .AddCookie("CookieAuth", options =>
    {
        options.LoginPath = "/TaiKhoan/DangNhap";
        options.AccessDeniedPath = "/TaiKhoan/TuChoiTruyCap";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
    });

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

//app.UseHttpsRedirection();
app.UseRouting();

app.UseAuthentication(); // Bắt buộc đặt trước UseAuthorization
app.UseAuthorization();

app.MapStaticAssets();

// 1. Route trang chủ gốc "/" mở thẳng màn hình Đăng nhập
app.MapControllerRoute(
    name: "root",
    pattern: "",
    defaults: new { controller = "TaiKhoan", action = "DangNhap" });

// 2. Route chuẩn cho tất cả Controller (SanPham, Ban, Dashboard, ThuNgan, PhaChe...)
app.MapControllerRoute(
    name: "default",
    pattern: "{controller}/{action=Index}/{id?}")
    .WithStaticAssets();

app.MapHub<CafeHub>("/cafeHub");

app.Run();