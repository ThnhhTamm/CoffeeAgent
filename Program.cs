using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Data;
using CoffeeAgent.Hubs;

// Bắt buộc đặt dòng này trên cùng để Npgsql chấp nhận DateTime.Now mà không lỗi UTC
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();
builder.Services.AddSignalR();

// Ưu tiên biến môi trường DATABASE_URL (trên Render), nếu chạy local thì lấy DefaultConnection trong appsettings.json
var rawConnStr = Environment.GetEnvironmentVariable("DATABASE_URL")
                 ?? builder.Configuration.GetConnectionString("DefaultConnection");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(ConvertPostgresUrlToConnectionString(rawConnStr)));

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

static string ConvertPostgresUrlToConnectionString(string? connStr)
{
    if (string.IsNullOrWhiteSpace(connStr))
        throw new InvalidOperationException("Chưa cấu hình chuỗi kết nối PostgreSQL!");

    if (connStr.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
        connStr.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        var uri = new Uri(connStr);
        var userInfo = uri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(userInfo[0]);
        var pass = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "";
        var db = uri.AbsolutePath.TrimStart('/');
        var port = uri.Port > 0 ? uri.Port : 5432;

        return $"Host={uri.Host};Port={port};Database={db};Username={user};Password={pass};SSL Mode=Require;Trust Server Certificate=true;";
    }

    return connStr;
}