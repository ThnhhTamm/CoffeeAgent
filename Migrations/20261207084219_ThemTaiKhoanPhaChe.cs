using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CoffeeAgent.Migrations
{
    /// <inheritdoc />
    public partial class ThemTaiKhoanPhaChe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "TaiKhoan",
                columns: new[] { "MaTaiKhoan", "HoTen", "MatKhau", "TenDangNhap", "VaiTro" },
                values: new object[] { 3, "Nhân viên Pha chế", "123456", "phache", "PhaChe" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "TaiKhoan",
                keyColumn: "MaTaiKhoan",
                keyValue: 3);
        }
    }
}
