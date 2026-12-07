using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace CoffeeAgent.Migrations
{
    /// <inheritdoc />
    public partial class KhoiTaoCSDL : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Ban",
                columns: table => new
                {
                    MaBan = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TenBan = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    MaQR = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    TrangThai = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Ban", x => x.MaBan);
                });

            migrationBuilder.CreateTable(
                name: "DanhMuc",
                columns: table => new
                {
                    MaDanhMuc = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TenDanhMuc = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DanhMuc", x => x.MaDanhMuc);
                });

            migrationBuilder.CreateTable(
                name: "TaiKhoan",
                columns: table => new
                {
                    MaTaiKhoan = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TenDangNhap = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    MatKhau = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    HoTen = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    VaiTro = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaiKhoan", x => x.MaTaiKhoan);
                });

            migrationBuilder.CreateTable(
                name: "HoaDon",
                columns: table => new
                {
                    MaHoaDon = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MaBan = table.Column<int>(type: "INTEGER", nullable: false),
                    NgayTao = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TongTien = table.Column<decimal>(type: "TEXT", nullable: false),
                    TrangThai = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HoaDon", x => x.MaHoaDon);
                    table.ForeignKey(
                        name: "FK_HoaDon_Ban_MaBan",
                        column: x => x.MaBan,
                        principalTable: "Ban",
                        principalColumn: "MaBan",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "YeuCauHoTro",
                columns: table => new
                {
                    MaYeuCau = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MaBan = table.Column<int>(type: "INTEGER", nullable: false),
                    LoaiYeuCau = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    NoiDung = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    ThoiGianTao = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TrangThai = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_YeuCauHoTro", x => x.MaYeuCau);
                    table.ForeignKey(
                        name: "FK_YeuCauHoTro_Ban_MaBan",
                        column: x => x.MaBan,
                        principalTable: "Ban",
                        principalColumn: "MaBan",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SanPham",
                columns: table => new
                {
                    MaSanPham = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TenSanPham = table.Column<string>(type: "TEXT", maxLength: 150, nullable: false),
                    DonGia = table.Column<decimal>(type: "TEXT", nullable: false),
                    MoTa = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    HinhAnh = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    DangBan = table.Column<bool>(type: "INTEGER", nullable: false),
                    MaDanhMuc = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SanPham", x => x.MaSanPham);
                    table.ForeignKey(
                        name: "FK_SanPham_DanhMuc_MaDanhMuc",
                        column: x => x.MaDanhMuc,
                        principalTable: "DanhMuc",
                        principalColumn: "MaDanhMuc",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ChiTietHoaDon",
                columns: table => new
                {
                    MaChiTiet = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    MaHoaDon = table.Column<int>(type: "INTEGER", nullable: false),
                    MaSanPham = table.Column<int>(type: "INTEGER", nullable: false),
                    SoLuong = table.Column<int>(type: "INTEGER", nullable: false),
                    DonGiaLucDat = table.Column<decimal>(type: "TEXT", nullable: false),
                    GhiChu = table.Column<string>(type: "TEXT", maxLength: 255, nullable: true),
                    TrangThaiMon = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChiTietHoaDon", x => x.MaChiTiet);
                    table.ForeignKey(
                        name: "FK_ChiTietHoaDon_HoaDon_MaHoaDon",
                        column: x => x.MaHoaDon,
                        principalTable: "HoaDon",
                        principalColumn: "MaHoaDon",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChiTietHoaDon_SanPham_MaSanPham",
                        column: x => x.MaSanPham,
                        principalTable: "SanPham",
                        principalColumn: "MaSanPham",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "Ban",
                columns: new[] { "MaBan", "MaQR", "TenBan", "TrangThai" },
                values: new object[,]
                {
                    { 1, "BAN-01", "Bàn 01", "Trong" },
                    { 2, "BAN-02", "Bàn 02", "Trong" },
                    { 3, "BAN-03", "Bàn 03", "Trong" },
                    { 4, "BAN-04", "Bàn 04", "Trong" },
                    { 5, "BAN-05", "Bàn 05", "Trong" }
                });

            migrationBuilder.InsertData(
                table: "DanhMuc",
                columns: new[] { "MaDanhMuc", "TenDanhMuc" },
                values: new object[,]
                {
                    { 1, "Cà phê" },
                    { 2, "Trà trái cây" },
                    { 3, "Bánh ngọt" }
                });

            migrationBuilder.InsertData(
                table: "TaiKhoan",
                columns: new[] { "MaTaiKhoan", "HoTen", "MatKhau", "TenDangNhap", "VaiTro" },
                values: new object[] { 1, "Quản trị viên", "123456", "admin", "Admin" });

            migrationBuilder.InsertData(
                table: "SanPham",
                columns: new[] { "MaSanPham", "DangBan", "DonGia", "HinhAnh", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[,]
                {
                    { 1, true, 25000m, null, 1, "Cà phê rang xay đậm vị truyền thống", "Cà phê đen đá" },
                    { 2, true, 29000m, null, 1, "Cà phê phin kết hợp sữa đặc béo ngậy", "Cà phê nâu đá" },
                    { 3, true, 32000m, null, 1, "Nhiều sữa tươi, thơm nhẹ mùi cà phê", "Bạc xỉu" },
                    { 4, true, 39000m, null, 2, "Trà đen thanh mát cùng đào miếng và sả tươi", "Trà đào cam sả" },
                    { 5, true, 39000m, null, 2, "Hương hoa hồng dịu nhẹ kèm vải ngâm giòn", "Trà vải hoa hồng" },
                    { 6, true, 35000m, null, 3, "Bánh sừng bò nướng giòn thơm bơ", "Bánh Croissant bơ tỏi" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChiTietHoaDon_MaHoaDon",
                table: "ChiTietHoaDon",
                column: "MaHoaDon");

            migrationBuilder.CreateIndex(
                name: "IX_ChiTietHoaDon_MaSanPham",
                table: "ChiTietHoaDon",
                column: "MaSanPham");

            migrationBuilder.CreateIndex(
                name: "IX_HoaDon_MaBan",
                table: "HoaDon",
                column: "MaBan");

            migrationBuilder.CreateIndex(
                name: "IX_SanPham_MaDanhMuc",
                table: "SanPham",
                column: "MaDanhMuc");

            migrationBuilder.CreateIndex(
                name: "IX_YeuCauHoTro_MaBan",
                table: "YeuCauHoTro",
                column: "MaBan");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChiTietHoaDon");

            migrationBuilder.DropTable(
                name: "TaiKhoan");

            migrationBuilder.DropTable(
                name: "YeuCauHoTro");

            migrationBuilder.DropTable(
                name: "HoaDon");

            migrationBuilder.DropTable(
                name: "SanPham");

            migrationBuilder.DropTable(
                name: "Ban");

            migrationBuilder.DropTable(
                name: "DanhMuc");
        }
    }
}
