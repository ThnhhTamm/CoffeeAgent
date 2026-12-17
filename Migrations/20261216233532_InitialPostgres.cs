using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace CoffeeAgent.Migrations
{
    /// <inheritdoc />
    public partial class InitialPostgres : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Ban",
                columns: table => new
                {
                    MaBan = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenBan = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    KhuVuc = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    MaQR = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TrangThai = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Ban", x => x.MaBan);
                });

            migrationBuilder.CreateTable(
                name: "DanhMuc",
                columns: table => new
                {
                    MaDanhMuc = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenDanhMuc = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DanhMuc", x => x.MaDanhMuc);
                });

            migrationBuilder.CreateTable(
                name: "TaiKhoan",
                columns: table => new
                {
                    MaTaiKhoan = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenDangNhap = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    MatKhau = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    HoTen = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    VaiTro = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaiKhoan", x => x.MaTaiKhoan);
                });

            migrationBuilder.CreateTable(
                name: "HoaDon",
                columns: table => new
                {
                    MaHoaDon = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    MaBan = table.Column<int>(type: "integer", nullable: false),
                    NgayTao = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    TongTien = table.Column<decimal>(type: "numeric", nullable: false),
                    TrangThai = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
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
                    MaYeuCau = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    MaBan = table.Column<int>(type: "integer", nullable: false),
                    LoaiYeuCau = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    NoiDung = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ThoiGianTao = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    TrangThai = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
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
                    MaSanPham = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenSanPham = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    DonGia = table.Column<decimal>(type: "numeric", nullable: false),
                    MoTa = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    HinhAnh = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    DangBan = table.Column<bool>(type: "boolean", nullable: false),
                    MaDanhMuc = table.Column<int>(type: "integer", nullable: false)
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
                    MaChiTiet = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    MaHoaDon = table.Column<int>(type: "integer", nullable: false),
                    MaSanPham = table.Column<int>(type: "integer", nullable: false),
                    SoLuong = table.Column<int>(type: "integer", nullable: false),
                    DonGiaLucDat = table.Column<decimal>(type: "numeric", nullable: false),
                    GhiChu = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    TrangThaiMon = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false)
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
                columns: new[] { "MaBan", "KhuVuc", "MaQR", "TenBan", "TrangThai" },
                values: new object[,]
                {
                    { 1, "Tầng 1", "BAN-01", "Tầng 1 - Bàn 01", "Trong" },
                    { 2, "Tầng 1", "BAN-02", "Tầng 1 - Bàn 02", "Trong" },
                    { 3, "Tầng 1", "BAN-03", "Tầng 1 - Bàn 03", "Trong" },
                    { 4, "Tầng 1", "BAN-04", "Tầng 1 - Bàn 04", "Trong" },
                    { 5, "Tầng 1", "BAN-05", "Tầng 1 - Bàn 05", "Trong" },
                    { 6, "Tầng 1", "BAN-06", "Tầng 1 - Bàn 06", "Trong" },
                    { 7, "Tầng 1", "BAN-07", "Tầng 1 - Bàn 07", "Trong" },
                    { 8, "Tầng 1", "BAN-08", "Tầng 1 - Bàn 08", "Trong" },
                    { 9, "Tầng 1", "BAN-09", "Tầng 1 - Bàn 09", "Trong" },
                    { 10, "Tầng 1", "BAN-10", "Tầng 1 - Bàn 10", "Trong" },
                    { 11, "Tầng 1", "BAN-11", "Tầng 1 - Bàn 11", "Trong" },
                    { 12, "Tầng 1", "BAN-12", "Tầng 1 - Bàn 12", "Trong" },
                    { 13, "Tầng 1", "BAN-13", "Tầng 1 - Bàn 13", "Trong" },
                    { 14, "Tầng 1", "BAN-14", "Tầng 1 - Bàn 14", "Trong" },
                    { 15, "Tầng 1", "BAN-15", "Tầng 1 - Bàn 15", "Trong" },
                    { 16, "Tầng 1", "BAN-16", "Tầng 2 - Bàn 16", "Trong" },
                    { 17, "Tầng 1", "BAN-17", "Tầng 2 - Bàn 17", "Trong" },
                    { 18, "Tầng 1", "BAN-18", "Tầng 2 - Bàn 18", "Trong" },
                    { 19, "Tầng 1", "BAN-19", "Tầng 2 - Bàn 19", "Trong" },
                    { 20, "Tầng 1", "BAN-20", "Tầng 2 - Bàn 20", "Trong" },
                    { 21, "Tầng 1", "BAN-21", "Tầng 2 - Bàn 21", "Trong" },
                    { 22, "Tầng 1", "BAN-22", "Tầng 2 - Bàn 22", "Trong" },
                    { 23, "Tầng 1", "BAN-23", "Tầng 2 - Bàn 23", "Trong" },
                    { 24, "Tầng 1", "BAN-24", "Tầng 2 - Bàn 24", "Trong" },
                    { 25, "Tầng 1", "BAN-25", "Tầng 2 - Bàn 25", "Trong" },
                    { 26, "Tầng 1", "BAN-26", "Tầng 2 - Bàn 26", "Trong" },
                    { 27, "Tầng 1", "BAN-27", "Tầng 2 - Bàn 27", "Trong" },
                    { 28, "Tầng 1", "BAN-28", "Tầng 2 - Bàn 28", "Trong" },
                    { 29, "Tầng 1", "BAN-29", "Tầng 2 - Bàn 29", "Trong" },
                    { 30, "Tầng 1", "BAN-30", "Tầng 2 - Bàn 30", "Trong" },
                    { 31, "Tầng 1", "BAN-31", "Sân vườn - Bàn 31", "Trong" },
                    { 32, "Tầng 1", "BAN-32", "Sân vườn - Bàn 32", "Trong" },
                    { 33, "Tầng 1", "BAN-33", "Sân vườn - Bàn 33", "Trong" },
                    { 34, "Tầng 1", "BAN-34", "Sân vườn - Bàn 34", "Trong" },
                    { 35, "Tầng 1", "BAN-35", "Sân vườn - Bàn 35", "Trong" },
                    { 36, "Tầng 1", "BAN-36", "Sân vườn - Bàn 36", "Trong" },
                    { 37, "Tầng 1", "BAN-37", "Sân vườn - Bàn 37", "Trong" },
                    { 38, "Tầng 1", "BAN-38", "Sân vườn - Bàn 38", "Trong" },
                    { 39, "Tầng 1", "BAN-39", "Sân vườn - Bàn 39", "Trong" },
                    { 40, "Tầng 1", "BAN-40", "Sân vườn - Bàn 40", "Trong" },
                    { 41, "Tầng 1", "BAN-41", "Sân vườn - Bàn 41", "Trong" },
                    { 42, "Tầng 1", "BAN-42", "Sân vườn - Bàn 42", "Trong" },
                    { 43, "Tầng 1", "BAN-43", "Sân vườn - Bàn 43", "Trong" },
                    { 44, "Tầng 1", "BAN-44", "Sân vườn - Bàn 44", "Trong" },
                    { 45, "Tầng 1", "BAN-45", "Sân vườn - Bàn 45", "Trong" }
                });

            migrationBuilder.InsertData(
                table: "DanhMuc",
                columns: new[] { "MaDanhMuc", "TenDanhMuc" },
                values: new object[,]
                {
                    { 1, "Cà phê truyền thống & Máy" },
                    { 2, "Trà trái cây nhiệt đới" },
                    { 3, "Trà sữa & Macchiato" },
                    { 4, "Đá xay (Ice Blended)" },
                    { 5, "Nước ép & Sinh tố" },
                    { 6, "Bánh ngọt & Ăn nhẹ" }
                });

            migrationBuilder.InsertData(
                table: "TaiKhoan",
                columns: new[] { "MaTaiKhoan", "HoTen", "MatKhau", "TenDangNhap", "VaiTro" },
                values: new object[,]
                {
                    { 1, "Quản lý cửa hàng", "123456", "admin", "Admin" },
                    { 2, "Nhân viên Thu ngân", "123456", "thungan", "ThuNgan" },
                    { 3, "Nhân viên Pha chế", "123456", "phache", "PhaChe" }
                });

            migrationBuilder.InsertData(
                table: "SanPham",
                columns: new[] { "MaSanPham", "DangBan", "DonGia", "HinhAnh", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[,]
                {
                    { 1, true, 25000m, null, 1, "Cà phê Robusta rang mộc đậm vị, đắng thanh hậu ngọt", "Cà phê đen đá" },
                    { 2, true, 25000m, null, 1, "Cà phê phin truyền thống giữ ấm, thơm nồng", "Cà phê đen nóng" },
                    { 3, true, 29000m, null, 1, "Cà phê phin đậm đà hòa quyện sữa đặc béo ngậy", "Cà phê nâu đá" },
                    { 4, true, 29000m, null, 1, "Sữa đặc ấm nóng quyện cùng cốt cà phê nguyên chất", "Cà phê nâu nóng" },
                    { 5, true, 32000m, null, 1, "Nhiều sữa tươi và sữa đặc, vị cà phê nhẹ nhàng dễ uống", "Bạc xỉu đá" },
                    { 6, true, 35000m, null, 1, "Lớp kem muối mặn béo mịn phủ trên nền cà phê đậm vị", "Cà phê muối Huế" },
                    { 7, true, 39000m, null, 1, "Cốt dừa xay tuyết béo thơm kết hợp cà phê phin", "Cà phê cốt dừa" },
                    { 8, true, 42000m, null, 1, "Kem trứng đánh bông mịn như tiramisu phủ trên cà phê nóng", "Cà phê trứng Hà Nội" },
                    { 9, true, 35000m, null, 1, "Espresso Arabica pha loãng với nước tinh khiết, thanh mát", "Americano đá" },
                    { 10, true, 45000m, null, 1, "Espresso kết hợp sữa tươi đánh nóng tạo hình mịn màng", "Latte nóng nghệ thuật" },
                    { 11, true, 45000m, null, 1, "Cân bằng giữa Espresso, sữa tươi và lớp bọt sữa dày", "Cappuccino đá" },
                    { 12, false, 49000m, null, 1, "Sữa tươi thơm vani, Espresso và sốt caramel ngọt ngào", "Caramel Macchiato" },
                    { 13, true, 39000m, null, 2, "Trà đen thanh mát kết hợp đào miếng giòn, cam vàng và sả tươi", "Trà đào cam sả" },
                    { 14, true, 39000m, null, 2, "Hương hoa hồng dịu nhẹ cùng trái vải ngâm ngọt thanh", "Trà vải hoa hồng" },
                    { 15, true, 45000m, null, 2, "Trà ô long sen bùi bùi phủ lớp kem cheese mặn béo", "Trà sen vàng kem phô mai" },
                    { 16, true, 39000m, null, 2, "Mứt dâu tằm Đà Lạt chua ngọt giải nhiệt cực đã", "Trà dâu tằm pha lê" },
                    { 17, true, 32000m, null, 2, "Chanh vàng thơm tinh dầu vỏ giã tay cùng trà nhài", "Trà chanh giã tay Quảng Đông" },
                    { 18, true, 38000m, null, 2, "Vị ổi hồng thơm lừng kết hợp hạt chia tốt cho sức khỏe", "Trà ổi hồng hạt chia" },
                    { 19, true, 42000m, null, 2, "Mãng cầu xiêm dầm tươi chua ngọt tự nhiên trên nền trà nhài", "Trà mãng cầu tươi" },
                    { 20, true, 39000m, null, 2, "Mix xoài, dứa, chanh leo tươi mát giàu vitamin C", "Trà nhiệt đới chanh leo" },
                    { 21, true, 39000m, null, 2, "Hương dưa lưới Nhật Bản ngọt dịu, ít calo", "Trà dưa lưới thanh mát" },
                    { 22, true, 32000m, null, 2, "Mật ong rừng ấm dịu cùng quất tươi và nha đam giòn", "Trà quất mật ong nha đam" },
                    { 23, true, 35000m, null, 3, "Hồng trà đậm vị sữa béo kèm trân châu đen dẻo mềm", "Trà sữa truyền thống trân châu" },
                    { 24, true, 39000m, null, 3, "Trà ô long rang thơm mùi khói nhẹ, hậu vị thanh không ngấy", "Trà sữa Ô long nướng" },
                    { 25, true, 42000m, null, 3, "Sữa tươi thanh trùng không đường quyện trân châu nấu đường đen", "Sữa tươi trân châu đường đen" },
                    { 26, true, 45000m, null, 3, "Bột trà xanh Uji nguyên chất đánh mịn cùng sữa tươi", "Matcha Latte Nhật Bản" },
                    { 27, true, 42000m, null, 3, "Khoai môn tươi nghiền bùi béo hòa cùng trà sữa nhài", "Trà sữa Khoai môn nghiền" },
                    { 28, true, 39000m, null, 3, "Hồng trà nguyên lá thanh mát phủ lớp kem phô mai sánh mịn", "Hồng trà Kem Cheese" },
                    { 29, true, 35000m, null, 3, "Trà xanh Thái Lan thơm mùi thảo mộc đặc trưng", "Trà sữa Thái xanh" },
                    { 30, true, 42000m, null, 3, "Vị cacao nguyên chất đắng nhẹ quyện sữa tươi", "Trà sữa Socola Bỉ" },
                    { 31, false, 39000m, null, 3, "Hương cam Bergamot sang trọng đặc trưng của trà Anh Quốc", "Trà sữa Bá Tước (Earl Grey)" },
                    { 32, true, 49000m, null, 4, "Trà xanh Nhật Bản xay nhuyễn cùng đá tuyết và kem whipping", "Matcha đá xay kem tươi" },
                    { 33, true, 49000m, null, 4, "Bánh quy Oreo giòn tan xay cùng sữa tươi và kem béo", "Cookie Oreo đá xay" },
                    { 34, true, 49000m, null, 4, "Cà phê Espresso xay lạnh cùng sốt caramel thơm lừng", "Caramel Cà phê đá xay" },
                    { 35, true, 49000m, null, 4, "Socola đậm đà kèm hạt choco chip giòn rụm", "Socola Chip đá xay" },
                    { 36, true, 45000m, null, 4, "Sữa chua nguyên chất xay cùng mứt việt quất chua ngọt", "Việt quất sữa chua đá xay" },
                    { 37, true, 45000m, null, 4, "Xoài chín vàng xay mịn mát lạnh sảng khoái", "Xoài nhiệt đới đá xay" },
                    { 38, true, 35000m, null, 5, "100% cam sành vắt tươi không chất bảo quản", "Nước ép cam tươi nguyên chất" },
                    { 39, true, 32000m, null, 5, "Dưa hấu đỏ ngọt mát thêm chút lá bạc hà tươi", "Nước ép dưa hấu bạc hà" },
                    { 40, true, 38000m, null, 5, "Hỗn hợp detox đẹp da, chua ngọt thanh khiết", "Nước ép dứa táo xanh" },
                    { 41, true, 38000m, null, 5, "Giàu vitamin A và C, vị ngọt tự nhiên dễ uống", "Nước ép cà rốt cam vàng" },
                    { 42, true, 45000m, null, 5, "Bơ sáp dẻo mịn xay cùng sữa đặc và sữa tươi béo ngậy", "Sinh tố bơ sáp Đắk Lắk" },
                    { 43, true, 45000m, null, 5, "Dâu tây tươi Đà Lạt xay cùng sữa chua dẻo", "Sinh tố dâu tây sữa chua" },
                    { 44, true, 32000m, null, 5, "Sữa chua dẻo đánh đá rưới thêm cốt cà phê đen thơm", "Sữa chua đánh đá cà phê" },
                    { 45, true, 35000m, null, 6, "Bánh sừng bò ngàn lớp nướng giòn phủ sốt bơ tỏi thơm", "Bánh Croissant bơ tỏi" },
                    { 46, true, 42000m, null, 6, "Phô mai Mascarpone mềm mịn thấm đẫm hương cà phê cacao", "Bánh Tiramisu Ý" },
                    { 47, true, 39000m, null, 6, "Cốt bánh mềm nhẹ phủ lớp thạch chanh leo chua thanh", "Bánh Mousse Chanh leo" },
                    { 48, true, 45000m, null, 6, "Bánh phô mai cháy Basque béo ngậy tan trong miệng", "Bánh Cheesecake nướng" },
                    { 49, true, 35000m, null, 6, "Cốt bánh mềm xốp phủ ruốc gà, sốt dầu trứng và trứng muối", "Bánh Bông lan trứng muối" },
                    { 50, true, 15000m, null, 6, "Hạt hướng dương rang giòn nhâm nhi trò chuyện", "Hướng dương rang mộc" }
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
