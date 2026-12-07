using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace CoffeeAgent.Migrations
{
    /// <inheritdoc />
    public partial class DuLieuQuyMoLon : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 1,
                column: "TenBan",
                value: "Tầng 1 - Bàn 01");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 2,
                column: "TenBan",
                value: "Tầng 1 - Bàn 02");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 3,
                column: "TenBan",
                value: "Tầng 1 - Bàn 03");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 4,
                column: "TenBan",
                value: "Tầng 1 - Bàn 04");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 5,
                column: "TenBan",
                value: "Tầng 1 - Bàn 05");

            migrationBuilder.InsertData(
                table: "Ban",
                columns: new[] { "MaBan", "MaQR", "TenBan", "TrangThai" },
                values: new object[,]
                {
                    { 6, "BAN-06", "Tầng 1 - Bàn 06", "Trong" },
                    { 7, "BAN-07", "Tầng 1 - Bàn 07", "Trong" },
                    { 8, "BAN-08", "Tầng 1 - Bàn 08", "Trong" },
                    { 9, "BAN-09", "Tầng 1 - Bàn 09", "Trong" },
                    { 10, "BAN-10", "Tầng 1 - Bàn 10", "Trong" },
                    { 11, "BAN-11", "Tầng 1 - Bàn 11", "Trong" },
                    { 12, "BAN-12", "Tầng 1 - Bàn 12", "Trong" },
                    { 13, "BAN-13", "Tầng 1 - Bàn 13", "Trong" },
                    { 14, "BAN-14", "Tầng 1 - Bàn 14", "Trong" },
                    { 15, "BAN-15", "Tầng 1 - Bàn 15", "Trong" },
                    { 16, "BAN-16", "Tầng 2 - Bàn 16", "Trong" },
                    { 17, "BAN-17", "Tầng 2 - Bàn 17", "Trong" },
                    { 18, "BAN-18", "Tầng 2 - Bàn 18", "Trong" },
                    { 19, "BAN-19", "Tầng 2 - Bàn 19", "Trong" },
                    { 20, "BAN-20", "Tầng 2 - Bàn 20", "Trong" },
                    { 21, "BAN-21", "Tầng 2 - Bàn 21", "Trong" },
                    { 22, "BAN-22", "Tầng 2 - Bàn 22", "Trong" },
                    { 23, "BAN-23", "Tầng 2 - Bàn 23", "Trong" },
                    { 24, "BAN-24", "Tầng 2 - Bàn 24", "Trong" },
                    { 25, "BAN-25", "Tầng 2 - Bàn 25", "Trong" },
                    { 26, "BAN-26", "Tầng 2 - Bàn 26", "Trong" },
                    { 27, "BAN-27", "Tầng 2 - Bàn 27", "Trong" },
                    { 28, "BAN-28", "Tầng 2 - Bàn 28", "Trong" },
                    { 29, "BAN-29", "Tầng 2 - Bàn 29", "Trong" },
                    { 30, "BAN-30", "Tầng 2 - Bàn 30", "Trong" },
                    { 31, "BAN-31", "Sân vườn - Bàn 31", "Trong" },
                    { 32, "BAN-32", "Sân vườn - Bàn 32", "Trong" },
                    { 33, "BAN-33", "Sân vườn - Bàn 33", "Trong" },
                    { 34, "BAN-34", "Sân vườn - Bàn 34", "Trong" },
                    { 35, "BAN-35", "Sân vườn - Bàn 35", "Trong" },
                    { 36, "BAN-36", "Sân vườn - Bàn 36", "Trong" },
                    { 37, "BAN-37", "Sân vườn - Bàn 37", "Trong" },
                    { 38, "BAN-38", "Sân vườn - Bàn 38", "Trong" },
                    { 39, "BAN-39", "Sân vườn - Bàn 39", "Trong" },
                    { 40, "BAN-40", "Sân vườn - Bàn 40", "Trong" },
                    { 41, "BAN-41", "Sân vườn - Bàn 41", "Trong" },
                    { 42, "BAN-42", "Sân vườn - Bàn 42", "Trong" },
                    { 43, "BAN-43", "Sân vườn - Bàn 43", "Trong" },
                    { 44, "BAN-44", "Sân vườn - Bàn 44", "Trong" },
                    { 45, "BAN-45", "Sân vườn - Bàn 45", "Trong" }
                });

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 1,
                column: "TenDanhMuc",
                value: "Cà phê truyền thống & Máy");

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 2,
                column: "TenDanhMuc",
                value: "Trà trái cây nhiệt đới");

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 3,
                column: "TenDanhMuc",
                value: "Trà sữa & Macchiato");

            migrationBuilder.InsertData(
                table: "DanhMuc",
                columns: new[] { "MaDanhMuc", "TenDanhMuc" },
                values: new object[,]
                {
                    { 4, "Đá xay (Ice Blended)" },
                    { 5, "Nước ép & Sinh tố" },
                    { 6, "Bánh ngọt & Ăn nhẹ" }
                });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 1,
                column: "MoTa",
                value: "Cà phê Robusta rang mộc đậm vị, đắng thanh hậu ngọt");

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 2,
                columns: new[] { "DonGia", "MoTa", "TenSanPham" },
                values: new object[] { 25000m, "Cà phê phin truyền thống giữ ấm, thơm nồng", "Cà phê đen nóng" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 3,
                columns: new[] { "DonGia", "MoTa", "TenSanPham" },
                values: new object[] { 29000m, "Cà phê phin đậm đà hòa quyện sữa đặc béo ngậy", "Cà phê nâu đá" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 4,
                columns: new[] { "DonGia", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 29000m, 1, "Sữa đặc ấm nóng quyện cùng cốt cà phê nguyên chất", "Cà phê nâu nóng" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 5,
                columns: new[] { "DonGia", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 32000m, 1, "Nhiều sữa tươi và sữa đặc, vị cà phê nhẹ nhàng dễ uống", "Bạc xỉu đá" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 6,
                columns: new[] { "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 1, "Lớp kem muối mặn béo mịn phủ trên nền cà phê đậm vị", "Cà phê muối Huế" });

            migrationBuilder.InsertData(
                table: "SanPham",
                columns: new[] { "MaSanPham", "DangBan", "DonGia", "HinhAnh", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[,]
                {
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
                    { 31, false, 39000m, null, 3, "Hương cam Bergamot sang trọng đặc trưng của trà Anh Quốc", "Trà sữa Bá Tước (Earl Grey)" }
                });

            migrationBuilder.UpdateData(
                table: "TaiKhoan",
                keyColumn: "MaTaiKhoan",
                keyValue: 1,
                column: "HoTen",
                value: "Quản lý cửa hàng");

            migrationBuilder.InsertData(
                table: "TaiKhoan",
                columns: new[] { "MaTaiKhoan", "HoTen", "MatKhau", "TenDangNhap", "VaiTro" },
                values: new object[] { 2, "Nhân viên Thu ngân", "123456", "thungan", "ThuNgan" });

            migrationBuilder.InsertData(
                table: "SanPham",
                columns: new[] { "MaSanPham", "DangBan", "DonGia", "HinhAnh", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[,]
                {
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 6);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 7);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 8);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 9);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 10);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 11);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 12);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 13);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 14);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 15);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 16);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 17);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 18);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 19);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 20);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 21);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 22);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 23);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 24);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 25);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 26);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 27);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 28);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 29);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 30);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 31);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 32);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 33);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 34);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 35);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 36);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 37);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 38);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 39);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 40);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 41);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 42);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 43);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 44);

            migrationBuilder.DeleteData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 45);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 7);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 8);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 9);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 10);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 11);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 12);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 13);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 14);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 15);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 16);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 17);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 18);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 19);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 20);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 21);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 22);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 23);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 24);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 25);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 26);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 27);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 28);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 29);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 30);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 31);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 32);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 33);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 34);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 35);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 36);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 37);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 38);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 39);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 40);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 41);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 42);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 43);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 44);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 45);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 46);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 47);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 48);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 49);

            migrationBuilder.DeleteData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 50);

            migrationBuilder.DeleteData(
                table: "TaiKhoan",
                keyColumn: "MaTaiKhoan",
                keyValue: 2);

            migrationBuilder.DeleteData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 4);

            migrationBuilder.DeleteData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 5);

            migrationBuilder.DeleteData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 6);

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 1,
                column: "TenBan",
                value: "Bàn 01");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 2,
                column: "TenBan",
                value: "Bàn 02");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 3,
                column: "TenBan",
                value: "Bàn 03");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 4,
                column: "TenBan",
                value: "Bàn 04");

            migrationBuilder.UpdateData(
                table: "Ban",
                keyColumn: "MaBan",
                keyValue: 5,
                column: "TenBan",
                value: "Bàn 05");

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 1,
                column: "TenDanhMuc",
                value: "Cà phê");

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 2,
                column: "TenDanhMuc",
                value: "Trà trái cây");

            migrationBuilder.UpdateData(
                table: "DanhMuc",
                keyColumn: "MaDanhMuc",
                keyValue: 3,
                column: "TenDanhMuc",
                value: "Bánh ngọt");

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 1,
                column: "MoTa",
                value: "Cà phê rang xay đậm vị truyền thống");

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 2,
                columns: new[] { "DonGia", "MoTa", "TenSanPham" },
                values: new object[] { 29000m, "Cà phê phin kết hợp sữa đặc béo ngậy", "Cà phê nâu đá" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 3,
                columns: new[] { "DonGia", "MoTa", "TenSanPham" },
                values: new object[] { 32000m, "Nhiều sữa tươi, thơm nhẹ mùi cà phê", "Bạc xỉu" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 4,
                columns: new[] { "DonGia", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 39000m, 2, "Trà đen thanh mát cùng đào miếng và sả tươi", "Trà đào cam sả" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 5,
                columns: new[] { "DonGia", "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 39000m, 2, "Hương hoa hồng dịu nhẹ kèm vải ngâm giòn", "Trà vải hoa hồng" });

            migrationBuilder.UpdateData(
                table: "SanPham",
                keyColumn: "MaSanPham",
                keyValue: 6,
                columns: new[] { "MaDanhMuc", "MoTa", "TenSanPham" },
                values: new object[] { 3, "Bánh sừng bò nướng giòn thơm bơ", "Bánh Croissant bơ tỏi" });

            migrationBuilder.UpdateData(
                table: "TaiKhoan",
                keyColumn: "MaTaiKhoan",
                keyValue: 1,
                column: "HoTen",
                value: "Quản trị viên");
        }
    }
}
